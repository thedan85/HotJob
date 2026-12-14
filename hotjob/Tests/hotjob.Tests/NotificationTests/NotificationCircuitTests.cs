using System.Data.Common;
using System.Reflection;
using System.Security.Claims;
using hotjob.Data;
using hotjob.DTOs.Job;
using hotjob.DTOs.Notifications;
using hotjob.Models;
using hotjob.Models.Application;
using hotjob.Models.Job;
using hotjob.Models.Resume;
using hotjob.Models.Users;
using hotjob.Services.Authentication;
using hotjob.Services.Candidate;
using hotjob.Services.Common;
using hotjob.Services.Notifications;
using hotjob.Tests.Support;
using hotjob.Tests.Support.ResumeParsing;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server.Circuits;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace hotjob.Tests.NotificationTests;

/// <summary>
/// Circuit invalidation state: count reconciliation, timers, identity changes,
/// lifecycle hooks, payload-free fan-out, and fresh-context overlap with a real writer.
/// </summary>
public sealed class NotificationCircuitTests
{
    private static readonly DateTimeOffset Start = new(2026, 10, 27, 8, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Bounded = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task Signals_RequeryCountWithoutIncrementing()
    {
        var inbox = new ScriptedInbox(_ => ServiceResult<int>.Ok(2));
        await using var state = CreateState(inbox, out var realtime);
        using var watch = new ChangeWatcher(state);
        state.SetConnected(true);
        await watch.Task.WaitAsync(Bounded);
        var callsAfterConnect = inbox.Calls;
        Assert.Equal(2, state.UnreadCount);

        await realtime.PublishAsync("user-1");
        await realtime.PublishAsync("user-1");
        await state.RefreshAsync().WaitAsync(Bounded);

        Assert.Equal(2, state.UnreadCount);
        Assert.True(inbox.Calls > callsAfterConnect);
    }

    [Fact]
    public async Task DroppedHint_ReconcilesAtThirtySeconds()
    {
        var connectionString = $"Data Source=circuit-timer-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        await using var fx = await TestFixture.CreateAsync(sqliteConnectionString: connectionString);
        var user = await fx.SeedUserAsync("timer@example.com");
        fx.Db.Notifications.Add(new Notification { UserId = user.Id, Title = "First", CreatedAt = Start.UtcDateTime });
        fx.Db.Notifications.Add(new Notification { UserId = user.Id, Title = "Second", CreatedAt = Start.UtcDateTime });
        await fx.Db.SaveChangesAsync();

        var clock = new ManualTimeProvider(Start);
        var auth = SignInAs(user.Id);
        await using var state = new NotificationCircuitState(
            new NotificationInboxService(fx.Services.GetRequiredService<IServiceScopeFactory>(), new RecordingBroadcaster()),
            new NotificationRealtime(NullLogger<NotificationRealtime>.Instance),
            auth,
            new CircuitDbGate(),
            clock);

        using var connectWatch = new ChangeWatcher(state);
        state.SetConnected(true);
        await connectWatch.Task.WaitAsync(Bounded);
        Assert.Equal(2, state.UnreadCount);

        fx.Db.Notifications.Add(new Notification { UserId = user.Id, Title = "Missed hint", CreatedAt = Start.UtcDateTime });
        await fx.Db.SaveChangesAsync();
        clock.Advance(TimeSpan.FromSeconds(29));
        Assert.Equal(2, state.UnreadCount);

        using var tickWatch = new ChangeWatcher(state);
        clock.Advance(TimeSpan.FromSeconds(1));
        await tickWatch.Task.WaitAsync(Bounded);

        Assert.Equal(3, state.UnreadCount);
        Assert.False(state.IsStale);
    }

    [Fact]
    public async Task Disconnect_PausesUntilReconnect()
    {
        var inbox = new ScriptedInbox(_ => ServiceResult<int>.Ok(7));
        var clock = new ManualTimeProvider(Start);
        await using var state = CreateState(inbox, out _, clock);
        using var connectWatch = new ChangeWatcher(state);
        state.SetConnected(true);
        await connectWatch.Task.WaitAsync(Bounded);
        Assert.Equal(1, inbox.Calls);

        state.SetConnected(false);
        clock.Advance(NotificationCircuitState.ReconciliationInterval);
        Assert.Equal(1, inbox.Calls);

        using var reconnectWatch = new ChangeWatcher(state);
        state.SetConnected(true);
        await reconnectWatch.Task.WaitAsync(Bounded);

        Assert.Equal(2, inbox.Calls);
        Assert.Equal(7, state.UnreadCount);
    }

    [Fact]
    public async Task SignalDuringRead_DrainsAgain()
    {
        var inbox = new ScriptedInbox(call => ServiceResult<int>.Ok(call == 1 ? 1 : 2))
        {
            FirstCallStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            ReleaseFirstCall = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        await using var state = CreateState(inbox, out _);

        var refresh = state.RefreshAsync();
        await inbox.FirstCallStarted.Task.WaitAsync(Bounded);
        state.RequestRefresh();
        inbox.ReleaseFirstCall!.TrySetResult();

        await refresh.WaitAsync(Bounded);

        Assert.Equal(2, inbox.Calls);
        Assert.Equal(2, state.UnreadCount);
    }

    [Fact]
    public async Task GateHeldByWriter_DoesNotDeadlock()
    {
        var gate = new CircuitDbGate();
        var inbox = new ScriptedInbox(_ => ServiceResult<int>.Ok(3))
        {
            FirstCallStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            ReleaseFirstCall = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        await using var state = CreateState(inbox, out var realtime, gate: gate);
        var gateHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holdGate = gate.RunAsync(async () =>
        {
            gateHeld.TrySetResult();
            await releaseGate.Task.WaitAsync(Bounded);
        });
        await gateHeld.Task.WaitAsync(Bounded);

        var publish = realtime.PublishAsync("user-1");
        await publish.WaitAsync(Bounded);
        Assert.True(publish.IsCompleted);

        var refresh = state.RefreshAsync();
        Assert.False(refresh.IsCompleted);
        Assert.Equal(0, inbox.Calls);

        releaseGate.TrySetResult();
        await holdGate.WaitAsync(Bounded);
        await inbox.FirstCallStarted.Task.WaitAsync(Bounded);
        inbox.ReleaseFirstCall!.TrySetResult();
        await refresh.WaitAsync(Bounded);

        Assert.Equal(3, state.UnreadCount);
    }

    [Fact]
    public async Task IdentitySwitch_DiscardsOldRead()
    {
        var inbox = new ScriptedInbox(call => call <= 1
            ? ServiceResult<int>.Ok(99)
            : ServiceResult<int>.Ok(4))
        {
            FirstCallStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            ReleaseFirstCall = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        var auth = SignInAs("user-1");
        await using var state = new NotificationCircuitState(
            inbox,
            new NotificationRealtime(NullLogger<NotificationRealtime>.Instance),
            auth,
            new CircuitDbGate(),
            new ManualTimeProvider(Start));
        var generationBefore = state.Generation;

        var stale = state.RefreshAsync();
        await inbox.FirstCallStarted.Task.WaitAsync(Bounded);
        auth.SignIn(Tokens("user-2"));
        inbox.ReleaseFirstCall!.TrySetResult();
        await stale.WaitAsync(Bounded);

        using var watch = new ChangeWatcher(state);
        state.RequestRefresh();
        await watch.Task.WaitAsync(Bounded);

        Assert.Equal("user-2", state.UserId);
        Assert.Equal(4, state.UnreadCount);
        Assert.True(state.Generation > generationBefore);
    }

    [Fact]
    public async Task DisabledAccount_ClearsAndSignsOut()
    {
        var inbox = new ScriptedInbox(_ => ServiceResult<int>.Fail(
            ServiceErrorType.Unauthorized, "Account is not active."));
        var auth = SignInAs("user-1");
        await using var state = new NotificationCircuitState(
            inbox,
            new NotificationRealtime(NullLogger<NotificationRealtime>.Instance),
            auth,
            new CircuitDbGate(),
            new ManualTimeProvider(Start));
        var generationBefore = state.Generation;

        await state.RefreshAsync().WaitAsync(Bounded);

        Assert.Null(state.UserId);
        Assert.Equal(0, state.UnreadCount);
        Assert.False(state.IsStale);
        Assert.True(state.Generation > generationBefore);
        var authentication = await auth.GetAuthenticationStateAsync();
        Assert.False(authentication.User.Identity!.IsAuthenticated);
    }

    [Fact]
    public async Task TransientFailure_PreservesStaleCount()
    {
        var inbox = new ScriptedInbox(call => call == 1
            ? ServiceResult<int>.Ok(5)
            : ServiceResult<int>.Fail(ServiceErrorType.Conflict, "database busy"));
        await using var state = CreateState(inbox, out _);
        using var firstWatch = new ChangeWatcher(state);
        state.RequestRefresh();
        await firstWatch.Task.WaitAsync(Bounded);
        Assert.Equal(5, state.UnreadCount);

        using var failedWatch = new ChangeWatcher(state);
        state.RequestRefresh();
        await failedWatch.Task.WaitAsync(Bounded);

        Assert.Equal(5, state.UnreadCount);
        Assert.True(state.IsStale);
    }

    [Fact]
    public async Task Dispose_UnsubscribesAndStopsTimer()
    {
        var inbox = new ScriptedInbox(_ => ServiceResult<int>.Ok(6));
        var clock = new ManualTimeProvider(Start);
        var realtime = new NotificationRealtime(NullLogger<NotificationRealtime>.Instance);
        var auth = SignInAs("user-1");
        var state = new NotificationCircuitState(inbox, realtime, auth, new CircuitDbGate(), clock);
        using var connectWatch = new ChangeWatcher(state);
        state.SetConnected(true);
        await connectWatch.Task.WaitAsync(Bounded);

        await state.DisposeAsync();
        var callsAtDispose = inbox.Calls;

        await realtime.PublishAsync("user-1");
        clock.Advance(TimeSpan.FromSeconds(90));
        auth.SignIn(Tokens("user-2"));
        await state.RefreshAsync().WaitAsync(Bounded);

        Assert.Equal(callsAtDispose, inbox.Calls);
        Assert.Equal("user-1", state.UserId);
        Assert.Equal(6, state.UnreadCount);
    }

    [Fact]
    public async Task LateUnauthorized_DoesNotSignOutNewIdentity()
    {
        var realtime = new BarricadedRealtime();
        var auth = SignInAs("user-1");
        // Registered before the state so the observer runs first and proves B's tokens
        // were written before A's unsubscribe barrier is released.
        var newerSessionWritten = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        auth.AuthenticationStateChanged += authentication =>
        {
            if (authentication.Result.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value == "user-2")
                newerSessionWritten.TrySetResult();
        };
        var inbox = new ScriptedInbox
        {
            ByUser = user => user == "user-1"
                ? ServiceResult<int>.Fail(ServiceErrorType.Unauthorized, "Account is not active.")
                : ServiceResult<int>.Ok(2)
        };
        await using var state = new NotificationCircuitState(
            inbox, realtime, auth, new CircuitDbGate(), new ManualTimeProvider(Start));

        realtime.ArmUnsubscribeBarrier();
        var refresh = Task.Run(() => state.RefreshAsync());
        await realtime.UnsubscribeStarted.Task.WaitAsync(Bounded);

        var switchToB = Task.Run(() => auth.SignIn(Tokens("user-2")));
        await newerSessionWritten.Task.WaitAsync(Bounded);
        realtime.ReleaseUnsubscribe.TrySetResult();
        await switchToB.WaitAsync(Bounded);
        await refresh.WaitAsync(Bounded);

        Assert.Equal("user-2", state.UserId);
        Assert.Equal(["user-2"], realtime.LiveUsers);
        var principal = await auth.GetAuthenticationStateAsync();
        Assert.True(principal.User.Identity!.IsAuthenticated);
    }

    [Fact]
    public async Task StaleUnauthorized_DoesNotClearSameUserReauthentication()
    {
        // Only the read captured before reauthentication is Unauthorized; the new session
        // must see a healthy inbox so the test isolates the stale-session clear.
        var inbox = new ScriptedInbox(call => call == 1
            ? ServiceResult<int>.Fail(ServiceErrorType.Unauthorized, "Account is not active.")
            : ServiceResult<int>.Ok(0))
        {
            FirstCallStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            ReleaseFirstCall = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        var auth = SignInAs("user-1");
        await using var state = new NotificationCircuitState(
            inbox,
            new NotificationRealtime(NullLogger<NotificationRealtime>.Instance),
            auth,
            new CircuitDbGate(),
            new ManualTimeProvider(Start));

        var refresh = state.RefreshAsync();
        await inbox.FirstCallStarted.Task.WaitAsync(Bounded);
        auth.SignOut();
        auth.SignIn(Tokens("user-1"));
        inbox.ReleaseFirstCall!.TrySetResult();
        await refresh.WaitAsync(Bounded);

        var principal = await auth.GetAuthenticationStateAsync();
        Assert.True(principal.User.Identity!.IsAuthenticated);
        Assert.Equal("user-1", state.UserId);
        Assert.Equal(0, state.UnreadCount);
        // Sign-out + sign-in advanced the generation, so the new session's own read
        // resolved the count; nothing remains stale.
        Assert.False(state.IsStale);
    }

    [Fact]
    public async Task SupersededUnauthorized_SameUser_MarksStaleAndRaisesChanged()
    {
        var inbox = new ScriptedInbox(call => call == 2
            ? ServiceResult<int>.Fail(ServiceErrorType.Unauthorized, "Account is not active.")
            : ServiceResult<int>.Ok(5))
        {
            GateOnCall = 2,
            FirstCallStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            ReleaseFirstCall = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        var auth = SignInAs("user-1");
        await using var state = new NotificationCircuitState(
            inbox,
            new NotificationRealtime(NullLogger<NotificationRealtime>.Instance),
            auth,
            new CircuitDbGate(),
            new ManualTimeProvider(Start));

        await state.RefreshAsync().WaitAsync(Bounded);
        Assert.Equal(5, state.UnreadCount);
        Assert.False(state.IsStale);

        using var watch = new ChangeWatcher(state);
        var refresh = state.RefreshAsync();
        await inbox.FirstCallStarted.Task.WaitAsync(Bounded);
        // Same user, new session revision: generation is unchanged, so the in-flight
        // read still owns the badge when its Unauthorized result lands.
        Assert.True(auth.SignIn(Tokens("user-1")));
        inbox.ReleaseFirstCall!.TrySetResult();
        await refresh.WaitAsync(Bounded);

        Assert.Equal("user-1", state.UserId);
        Assert.Equal(5, state.UnreadCount);
        Assert.True(state.IsStale);
        await watch.Task.WaitAsync(Bounded);
        var principal = await auth.GetAuthenticationStateAsync();
        Assert.True(principal.User.Identity!.IsAuthenticated);
    }

    [Fact]
    public async Task RefreshIdentityThenUnauthorized_ClearsAndSignsOut()
    {
        var inbox = new ScriptedInbox(_ => ServiceResult<int>.Fail(
            ServiceErrorType.Unauthorized, "Account is not active."));
        var auth = SignInAs("user-1");
        await using var state = new NotificationCircuitState(
            inbox,
            new NotificationRealtime(NullLogger<NotificationRealtime>.Instance),
            auth,
            new CircuitDbGate(),
            new ManualTimeProvider(Start));
        var generationBefore = state.Generation;

        // Profile edit keeps the UserId but advances the session revision.
        auth.RefreshIdentity("Updated name", "updated@example.com");

        await state.RefreshAsync().WaitAsync(Bounded);

        Assert.Null(state.UserId);
        Assert.Equal(0, state.UnreadCount);
        Assert.False(state.IsStale);
        Assert.True(state.Generation > generationBefore);
        var principal = await auth.GetAuthenticationStateAsync();
        Assert.False(principal.User.Identity!.IsAuthenticated);
    }

    [Fact]
    public async Task DelayedAuthEvent_DoesNotPairStalePrincipalWithCurrentSession()
    {
        var inbox = new ScriptedInbox(_ => ServiceResult<int>.Fail(
            ServiceErrorType.Unauthorized, "Account is not active."));
        var auth = SignInAs("user-2");
        await using var state = new NotificationCircuitState(
            inbox,
            new NotificationRealtime(NullLogger<NotificationRealtime>.Instance),
            auth,
            new CircuitDbGate(),
            new ManualTimeProvider(Start));
        Assert.Equal("user-2", state.UserId);

        // A delayed event carrying user-1 arrives while user-2 owns the session.
        var staleEvent = new TaskCompletionSource<AuthenticationState>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var apply = typeof(NotificationCircuitState).GetMethod(
            "ApplyIdentityAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var pending = (Task)apply.Invoke(state, [staleEvent.Task])!;
        staleEvent.SetResult(new AuthenticationState(PrincipalFor("user-1")));
        await pending.WaitAsync(Bounded);

        // The stale principal must not replace the current user or borrow its session.
        Assert.Equal("user-2", state.UserId);

        await state.RefreshAsync().WaitAsync(Bounded);

        Assert.Null(state.UserId);
        var principal = await auth.GetAuthenticationStateAsync();
        Assert.False(principal.User.Identity!.IsAuthenticated);
    }

    [Fact]
    public async Task SubscriptionInstallation_IsDiscardedAfterDisposal()
    {
        var realtime = new BarricadedRealtime();
        var auth = SignInAs("user-1");
        var state = new NotificationCircuitState(
            new ScriptedInbox(), realtime, auth, new CircuitDbGate(), new ManualTimeProvider(Start));

        realtime.ArmSubscribeBarrier();
        var switchTask = Task.Run(() => auth.SignIn(Tokens("user-2")));
        await realtime.SubscribeStarted.Task.WaitAsync(Bounded);

        await state.DisposeAsync();
        realtime.ReleaseSubscribe.TrySetResult();
        await switchTask.WaitAsync(Bounded);

        Assert.Empty(realtime.LiveUsers);
    }

    [Fact]
    public async Task SubscriptionInstallation_RejectsSupersededIdentity()
    {
        var realtime = new BarricadedRealtime();
        var auth = SignInAs("user-1");
        await using var state = new NotificationCircuitState(
            new ScriptedInbox(), realtime, auth, new CircuitDbGate(), new ManualTimeProvider(Start));

        realtime.ArmSubscribeBarrier();
        var older = Task.Run(() => auth.SignIn(Tokens("user-2")));
        await realtime.SubscribeStarted.Task.WaitAsync(Bounded);
        realtime.DisarmSubscribeBarrier();
        auth.SignIn(Tokens("user-3"));
        realtime.ReleaseSubscribe.TrySetResult();
        await older.WaitAsync(Bounded);

        Assert.Equal("user-3", state.UserId);
        Assert.Contains("user-3", realtime.LiveUsers);
        Assert.DoesNotContain("user-2", realtime.LiveUsers);
    }

    [Fact]
    public async Task ChangedCallbacks_StopAfterDisposalDuringDispatch()
    {
        var state = CreateState(new ScriptedInbox(_ => ServiceResult<int>.Ok(3)), out _);
        var secondCalls = 0;
        state.Changed += () => state.DisposeAsync().AsTask().GetAwaiter().GetResult();
        state.Changed += () => secondCalls++;

        state.RequestRefresh();
        await state.RefreshAsync().WaitAsync(Bounded);

        Assert.Equal(0, secondCalls);
    }

    [Fact]
    public async Task ChangedCallbacks_StopWhenDisposedBeforeDispatch()
    {
        var inbox = new ScriptedInbox(_ => ServiceResult<int>.Ok(4))
        {
            FirstCallStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            ReleaseFirstCall = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        var state = CreateState(inbox, out _);
        var callbacks = 0;
        state.Changed += () => callbacks++;

        var refresh = state.RefreshAsync();
        await inbox.FirstCallStarted.Task.WaitAsync(Bounded);
        await state.DisposeAsync();
        inbox.ReleaseFirstCall!.TrySetResult();
        await refresh.WaitAsync(Bounded);

        Assert.Equal(0, callbacks);
    }

    [Fact]
    public async Task Dispose_CompletesAfterInFlightCallbacks()
    {
        var state = CreateState(new ScriptedInbox(_ => ServiceResult<int>.Ok(5)), out _);
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarts = 0;
        state.Changed += () =>
        {
            firstStarted.TrySetResult();
            releaseFirst.Task.WaitAsync(Bounded).GetAwaiter().GetResult();
            firstFinished.TrySetResult();
        };
        state.Changed += () => Interlocked.Increment(ref secondStarts);

        var refresh = Task.Run(() => state.RefreshAsync());
        await firstStarted.Task.WaitAsync(Bounded);
        var disposeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposeTask = Task.Run(async () =>
        {
            disposeStarted.TrySetResult();
            await state.DisposeAsync();
        });
        var releaseTask = Task.Run(async () =>
        {
            await disposeStarted.Task.WaitAsync(Bounded);
            releaseFirst.TrySetResult();
        });

        await disposeTask.WaitAsync(Bounded);
        await firstFinished.Task.WaitAsync(Bounded);
        await releaseTask.WaitAsync(Bounded);
        await refresh.WaitAsync(Bounded);

        // The in-flight dispatch finished before disposal completed; no callback can
        // start afterwards because a later refresh is rejected by the disposed guard.
        Assert.True(firstFinished.Task.IsCompleted);
        Assert.Equal(1, secondStarts);
        await state.RefreshAsync().WaitAsync(Bounded);
        Assert.Equal(1, secondStarts);
    }

    [Fact]
    public async Task ScopedRegistrations_ResolveStateAndBothCircuitHandlersFromOneScope()
    {
        await using var fx = await TestFixture.CreateAsync();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(fx.Services.GetRequiredService<IServiceScopeFactory>());
        services.AddSingleton<INotificationRealtime, NotificationRealtime>();
        services.AddSingleton<INotificationBroadcaster, NotificationBroadcaster>();
        services.AddScoped<AuthSession>();
        services.AddSingleton<hotjob.Services.Authentication.ITokenService>(new hotjob.Services.Authentication.TokenService(Microsoft.Extensions.Options.Options.Create(new hotjob.Services.Authentication.JwtOptions { SecretKey = "test-secret-key-at-least-32-chars-long", Issuer = "HotJobTest", Audience = "HotJobTestClient", AccessTokenMinutes = 60 })));
        services.AddScoped<HotJobAuthStateProvider>();
        services.AddScoped<AuthenticationStateProvider>(provider =>
            provider.GetRequiredService<HotJobAuthStateProvider>());
        services.AddScoped<CircuitDbGate>();
        services.AddScoped<INotificationInboxService, NotificationInboxService>();
        services.AddScoped<NotificationCircuitState>();
        services.AddScoped<CircuitHandler, AccountStatusCircuitHandler>();
        services.AddScoped<CircuitHandler, NotificationCircuitHandler>();

        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var state = scope.ServiceProvider.GetRequiredService<NotificationCircuitState>();
        var handlers = scope.ServiceProvider.GetServices<CircuitHandler>().ToArray();

        Assert.NotNull(state);
        Assert.Equal(2, handlers.Length);
        Assert.Contains(handlers, handler => handler is AccountStatusCircuitHandler);
        Assert.Contains(handlers, handler => handler is NotificationCircuitHandler);
        Assert.Null(state.UserId);
    }

    [Fact]
    public async Task Broadcaster_DoesNotLogPayloads()
    {
        var logs = new RecordingLoggerProvider();
        using var factory = LoggerFactory.Create(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Debug);
            builder.AddProvider(logs);
        });
        var realtime = new CountingRealtime();
        var broadcaster = new NotificationBroadcaster(realtime, factory.CreateLogger<NotificationBroadcaster>());
        const string secretTitle = "Private: https://secret.example/interview/abcd";

        await broadcaster.NotifyAsync("user-1", secretTitle);

        var messages = string.Join("\n", logs.Messages);
        Assert.Contains("Invalidating notification inbox for user user-1.", messages);
        Assert.DoesNotContain(secretTitle, messages);
        Assert.Single(realtime.UserIds);
        Assert.Equal("user-1", Assert.Single(realtime.UserIds));
    }

    [Fact]
    public async Task Broadcaster_ContainsCancelledRealtime()
    {
        var broadcaster = new NotificationBroadcaster(
            new CancelingRealtime(), NullLogger<NotificationBroadcaster>.Instance);

        Assert.Null(await Record.ExceptionAsync(() => broadcaster.NotifyAsync("user-1", "title")));
    }

    [Fact]
    public async Task CircuitHandler_MapsConnectionLifecycle()
    {
        var inbox = new ScriptedInbox(_ => ServiceResult<int>.Ok(8));
        var clock = new ManualTimeProvider(Start);
        await using var state = CreateState(inbox, out _, clock);
        var handler = new NotificationCircuitHandler(state);

        using var upWatch = new ChangeWatcher(state);
        await handler.OnConnectionUpAsync(null!, default);
        await upWatch.Task.WaitAsync(Bounded);
        Assert.Equal(1, inbox.Calls);

        await handler.OnConnectionDownAsync(null!, default);
        clock.Advance(TimeSpan.FromSeconds(60));
        Assert.Equal(1, inbox.Calls);

        using var reconnectWatch = new ChangeWatcher(state);
        await handler.OnConnectionUpAsync(null!, default);
        await reconnectWatch.Task.WaitAsync(Bounded);
        Assert.Equal(2, inbox.Calls);

        await handler.OnCircuitClosedAsync(null!, default);
        clock.Advance(TimeSpan.FromSeconds(60));
        Assert.Equal(2, inbox.Calls);
    }

    [Fact]
    public async Task RealApplyAndRefresh_UseDistinctContextsWithoutEfConcurrencyFailure()
    {
        var connectionString = $"Data Source=circuit-overlap-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        var hold = new HoldFirstReadInterceptor();
        await using var fx = await TestFixture.CreateAsync(
            services => services.AddDbContext<ApplicationDbContext>(options => options.AddInterceptors(hold)),
            connectionString);

        var company = new CompanyProfile { CompanyName = "Overlap Co", Status = CompanyStatus.Approved };
        fx.Db.CompanyProfiles.Add(company);
        await fx.Db.SaveChangesAsync();
        var employer = await fx.SeedUserAsync("overlap-employer@example.com", "Str0ng!Pass1", AppRoles.Employer);
        fx.Db.Employers.Add(new Employer
        {
            UserId = employer.Id,
            CompanyProfileId = company.Id,
            FullName = "Employer",
            MembershipStatus = MembershipStatus.Active,
            IsActive = true
        });
        var candidate = await fx.SeedUserAsync("overlap-candidate@example.com", "Str0ng!Pass1", AppRoles.Candidate);
        var candidateProfile = new Candidate { UserId = candidate.Id, FullName = "Candidate" };
        fx.Db.Candidates.Add(candidateProfile);
        var job = new JobPosting
        {
            CompanyProfileId = company.Id,
            Title = "Overlap Job",
            Description = "Build APIs.",
            Status = JobStatus.Published
        };
        fx.Db.JobPostings.Add(job);
        await fx.Db.SaveChangesAsync();
        var resume = new Resume { CandidateId = candidateProfile.Id, Title = "CV", CreatedAt = Start.UtcDateTime };
        fx.Db.Resumes.Add(resume);
        await fx.Db.SaveChangesAsync();

        await using var producerDb = new ApplicationDbContext(
            new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseSqlite(connectionString)
                .AddInterceptors(hold)
                .Options);
        var producerConnection = producerDb.Database.GetDbConnection();
        var applicationService = new ApplicationService(
            producerDb, TimeProvider.System, NullLogger<ApplicationService>.Instance, new RecordingBroadcaster());

        var inboxServices = new ServiceCollection();
        inboxServices.AddLogging();
        inboxServices.AddDbContext<ApplicationDbContext>(options => options.UseSqlite(connectionString));
        await using var inboxProvider = inboxServices.BuildServiceProvider();
        var capturing = new CapturingScopeFactory(inboxProvider.GetRequiredService<IServiceScopeFactory>());
        var inbox = new NotificationInboxService(capturing, new RecordingBroadcaster());

        var auth = SignInAs(employer.Id);
        await using var state = new NotificationCircuitState(
            inbox,
            new NotificationRealtime(NullLogger<NotificationRealtime>.Instance),
            auth,
            new CircuitDbGate(),
            new ManualTimeProvider(Start));
        using var connectWatch = new ChangeWatcher(state);
        state.SetConnected(true);
        await connectWatch.Task.WaitAsync(Bounded);

        hold.Arm();
        var apply = applicationService.ApplyAsync(candidate.Id, job.Id, resume.Id, null);
        await hold.FirstReadStarted.Task.WaitAsync(Bounded);

        var refresh = state.RefreshAsync();
        await refresh.WaitAsync(Bounded);
        hold.Release();
        var applyResult = await apply.WaitAsync(Bounded);

        Assert.True(applyResult.Success, string.Join("; ", applyResult.Errors));
        Assert.False(state.IsStale);
        Assert.NotEqual(producerDb.ContextId, capturing.ContextId);
        Assert.NotNull(capturing.Connection);
        Assert.NotSame(producerConnection, capturing.Connection);
    }

    private static NotificationCircuitState CreateState(
        ScriptedInbox inbox,
        out NotificationRealtime realtime,
        ManualTimeProvider? clock = null,
        CircuitDbGate? gate = null)
    {
        realtime = new NotificationRealtime(NullLogger<NotificationRealtime>.Instance);
        return new NotificationCircuitState(
            inbox, realtime, SignInAs("user-1"), gate ?? new CircuitDbGate(),
            clock ?? new ManualTimeProvider(Start));
    }

    private static readonly TokenService TestTokenService = new(Microsoft.Extensions.Options.Options.Create(new JwtOptions
    {
        SecretKey = "test-secret-key-at-least-32-chars-long",
        Issuer = "HotJobTest",
        Audience = "HotJobTestClient",
        AccessTokenMinutes = 60
    }));

    private static HotJobAuthStateProvider SignInAs(string userId)
    {
        var provider = new HotJobAuthStateProvider(new AuthSession(), TestTokenService);
        Assert.True(provider.SignIn(Tokens(userId)));
        return provider;
    }

    private static AuthTokens Tokens(string userId)
    {
        var user = new ApplicationUser { Id = userId, Email = "user@example.com", UserName = "user@example.com", SecurityStamp = "stamp-1" };
        var accessToken = TestTokenService.CreateAccessToken(user, [AppRoles.Candidate], out var expiresAtUtc);
        return new AuthTokens(accessToken, expiresAtUtc, "refresh", DateTime.UtcNow.AddDays(1),
            userId, "user@example.com", [AppRoles.Candidate]);
    }

    private static ClaimsPrincipal PrincipalFor(string userId) => new(
        new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId)], "HotJobToken"));

    private sealed class ChangeWatcher : IDisposable
    {
        private readonly NotificationCircuitState state;
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Action handler;

        public ChangeWatcher(NotificationCircuitState state)
        {
            this.state = state;
            handler = () => completion.TrySetResult();
            state.Changed += handler;
        }

        public Task Task => completion.Task;

        public void Dispose() => state.Changed -= handler;
    }

    private sealed class ScriptedInbox(Func<int, ServiceResult<int>>? script = null) : INotificationInboxService
    {
        private int calls;

        public int Calls => Volatile.Read(ref calls);
        public TaskCompletionSource? FirstCallStarted { get; init; }
        public TaskCompletionSource? ReleaseFirstCall { get; init; }
        public int GateOnCall { get; init; } = 1;
        public Func<string?, ServiceResult<int>>? ByUser { get; init; }

        public async Task<ServiceResult<int>> UnreadCountAsync(
            string? userId, CancellationToken cancellationToken = default)
        {
            var call = Interlocked.Increment(ref calls);
            if (call == GateOnCall && FirstCallStarted is not null)
            {
                FirstCallStarted.TrySetResult();
                if (ReleaseFirstCall is not null)
                    await ReleaseFirstCall.Task.WaitAsync(cancellationToken);
            }

            return ByUser is not null
                ? ByUser(userId)
                : (script ?? (_ => ServiceResult<int>.Ok(7)))(call);
        }

        public Task<ServiceResult<PagedResponse<NotificationDto>>> ListAsync(
            string? userId, int page, int pageSize, CancellationToken cancellationToken = default) =>
            Task.FromResult(ServiceResult<PagedResponse<NotificationDto>>.Ok(new PagedResponse<NotificationDto>()));

        public Task<ServiceResult<NotificationDto>> MarkReadAsync(
            string? userId, int notificationId, CancellationToken cancellationToken = default) =>
            Task.FromResult(ServiceResult<NotificationDto>.Ok(
                new NotificationDto(notificationId, "title", null, false, default, null)));

        public Task<ServiceResult<int>> MarkAllReadAsync(
            string? userId, CancellationToken cancellationToken = default) =>
            Task.FromResult(ServiceResult<int>.Ok(0));
    }

    private sealed class CountingRealtime : INotificationRealtime
    {
        public List<string> UserIds { get; } = [];

        public IDisposable Subscribe(string userId, Func<Task> callback) => new NoopDisposable();

        public Task PublishAsync(string userId, CancellationToken cancellationToken = default)
        {
            UserIds.Add(userId);
            return Task.CompletedTask;
        }
    }

    private sealed class CancelingRealtime : INotificationRealtime
    {
        public IDisposable Subscribe(string userId, Func<Task> callback) => new NoopDisposable();

        public Task PublishAsync(string userId, CancellationToken cancellationToken = default) =>
            throw new OperationCanceledException();
    }

    private sealed class NoopDisposable : IDisposable
    {
        public void Dispose() { }
    }

    private sealed class BarricadedRealtime : INotificationRealtime
    {
        private readonly object sync = new();
        private readonly HashSet<string> live = new(StringComparer.Ordinal);
        private bool armSubscribe;
        private bool armUnsubscribe;

        public TaskCompletionSource SubscribeStarted { get; private set; } = NewTcs();
        public TaskCompletionSource ReleaseSubscribe { get; private set; } = NewTcs();
        public TaskCompletionSource UnsubscribeStarted { get; } = NewTcs();
        public TaskCompletionSource ReleaseUnsubscribe { get; } = NewTcs();

        public string[] LiveUsers
        {
            get { lock (sync) return live.ToArray(); }
        }

        public void ArmSubscribeBarrier()
        {
            SubscribeStarted = NewTcs();
            ReleaseSubscribe = NewTcs();
            lock (sync) armSubscribe = true;
        }

        public void DisarmSubscribeBarrier()
        {
            lock (sync) armSubscribe = false;
        }

        public void ArmUnsubscribeBarrier()
        {
            lock (sync) armUnsubscribe = true;
        }

        public IDisposable Subscribe(string userId, Func<Task> callback)
        {
            bool block;
            lock (sync)
            {
                live.Add(userId);
                block = armSubscribe;
                armSubscribe = false;
            }

            if (block)
            {
                SubscribeStarted.TrySetResult();
                try
                {
                    ReleaseSubscribe.Task.WaitAsync(Bounded).GetAwaiter().GetResult();
                }
                finally
                {
                    ReleaseSubscribe.TrySetResult();
                }
            }

            return new Entry(this, userId);
        }

        public Task PublishAsync(string userId, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        private static TaskCompletionSource NewTcs() =>
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private sealed class Entry(BarricadedRealtime owner, string userId) : IDisposable
        {
            public void Dispose()
            {
                lock (owner.sync) owner.live.Remove(userId);
                bool block;
                lock (owner.sync) block = owner.armUnsubscribe;
                if (block)
                {
                    owner.UnsubscribeStarted.TrySetResult();
                    try
                    {
                        owner.ReleaseUnsubscribe.Task.WaitAsync(Bounded).GetAwaiter().GetResult();
                    }
                    finally
                    {
                        owner.ReleaseUnsubscribe.TrySetResult();
                    }
                }
            }
        }
    }

    private sealed class HoldFirstReadInterceptor : DbCommandInterceptor
    {
        public TaskCompletionSource FirstReadStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int armed;

        public void Arm() => Interlocked.Exchange(ref armed, 1);
        public void Release() => release.TrySetResult();

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref armed, 0) == 1)
            {
                FirstReadStarted.TrySetResult();
                await release.Task.WaitAsync(cancellationToken);
            }

            return result;
        }
    }

    private sealed class CapturingScopeFactory(IServiceScopeFactory inner) : IServiceScopeFactory
    {
        public DbContextId ContextId { get; private set; }
        public DbConnection? Connection { get; private set; }

        public IServiceScope CreateScope()
        {
            var scope = inner.CreateScope();
            var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            ContextId = context.ContextId;
            Connection = context.Database.GetDbConnection();
            return scope;
        }
    }
}
