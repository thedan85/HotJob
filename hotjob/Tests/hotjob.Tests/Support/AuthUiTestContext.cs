using System.Reflection;
using hotjob.Components;
using hotjob.Components.Pages;
using hotjob.DTOs.Authentication;
using hotjob.Services.Admin;
using hotjob.Services.Authentication;
using hotjob.Services.Candidate;
using hotjob.Services.Common;
using hotjob.Services.JobAlerts;
using hotjob.Services.Notifications;
using hotjob.Services.Account.PasswordRecovery;
using hotjob.Services.Account.EmailVerification;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.HtmlRendering.Infrastructure;
using Microsoft.AspNetCore.Components.Web.HtmlRendering;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.JSInterop;

namespace hotjob.Tests.Support;

/// <summary>Roles already present in the circuit, and the starting browser URL.</summary>
internal sealed class AuthUiOptions
{
    public string[]? Roles { get; set; }
    public string Uri { get; set; } = "http://localhost/";
    public AuthJavaScript? JavaScript { get; set; }
    public string? UserId { get; set; }
    public TestFixture? Fixture { get; set; }
    public INotificationRealtime? NotificationRealtime { get; set; }
    public INotificationBroadcaster? NotificationBroadcaster { get; set; }
    public INotificationInboxService? Inbox { get; set; }
    public IAdminBroadcastService? AdminBroadcastService { get; set; }
    public IJobAlertService? JobAlertService { get; set; }
    public bool GateAuthStateReads { get; set; }
}

/// <summary>
/// StaticHtmlRenderer host that resolves InteractiveServer render modes through a
/// capturing activator, so real auth components can be rendered and their bound
/// handlers invoked without a browser circuit or any new test dependency.
/// </summary>
internal sealed class AuthUiTestContext : IAsyncDisposable
{
    private readonly ServiceProvider services;
    private readonly AuthUiRenderer renderer;
    private readonly CapturingActivator activator;
    private readonly AuthNavigation navigation;
    private readonly AuthSession session;
    private readonly TestFixture fixture;
    private readonly bool ownsFixture;
    private HtmlRootComponent? root;

    private AuthUiTestContext(ServiceProvider services, AuthUiRenderer renderer,
        CapturingActivator activator, AuthNavigation navigation, AuthSession session,
        AuthJavaScript javaScript, TestFixture fixture, bool ownsFixture)
    {
        this.services = services;
        this.renderer = renderer;
        this.activator = activator;
        this.navigation = navigation;
        this.session = session;
        this.fixture = fixture;
        this.ownsFixture = ownsFixture;
        JavaScript = javaScript;
    }

    public AuthNavigation Navigation => navigation;
    public AuthSession Session => session;
    public AuthJavaScript JavaScript { get; }
    public TestFixture Fixture => fixture;
    public HotJobAuthStateProvider Provider => services.GetRequiredService<HotJobAuthStateProvider>();
    public GatedAuthStateProvider? GatedAuthProvider =>
        services.GetService<AuthenticationStateProvider>() as GatedAuthStateProvider;
    public NotificationCircuitState State => services.GetRequiredService<NotificationCircuitState>();
    public NotificationFeed Feed => services.GetRequiredService<NotificationFeed>();
    public INotificationRealtime Realtime => services.GetRequiredService<INotificationRealtime>();
    public IReadOnlyList<IComponent> Components => activator.Components;
    public Dispatcher Dispatcher => renderer.Dispatcher;

    public static async Task<AuthUiTestContext> CreateAsync(AuthUiOptions? options = null)
    {
        options ??= new AuthUiOptions();
        var ownsFixture = options.Fixture is null;
        var fixture = options.Fixture ?? await TestFixture.CreateAsync(
            sqliteConnectionString: $"Data Source=auth-ui-{Guid.NewGuid():N};Mode=Memory;Cache=Shared");
        var session = new AuthSession();
        if (options.Roles is { Length: > 0 })
        {
            session.SetTokens(new AuthTokens("access", DateTime.UtcNow.AddHours(1), string.Empty,
                DateTime.UtcNow, options.UserId ?? "user-1", "auth@example.test", options.Roles));
        }

        var javaScript = options.JavaScript ?? new AuthJavaScript();
        javaScript.MintWith = fixture.TokenService;
        var navigation = new AuthNavigation(options.Uri);
        var activator = new CapturingActivator();
        var collection = new ServiceCollection();
        collection.AddLogging();
        collection.AddAuthorizationCore();
        collection.AddCascadingAuthenticationState();
        collection.AddSingleton(session);
        collection.AddSingleton<hotjob.Services.Authentication.ITokenService>(fixture.TokenService);
        collection.AddSingleton<HotJobAuthStateProvider>();
        if (options.GateAuthStateReads)
        {
            collection.AddSingleton<AuthenticationStateProvider>(
                s => new GatedAuthStateProvider(s.GetRequiredService<HotJobAuthStateProvider>()));
        }
        else
        {
            collection.AddSingleton<AuthenticationStateProvider>(
                s => s.GetRequiredService<HotJobAuthStateProvider>());
        }
        collection.AddSingleton<NavigationManager>(navigation);
        collection.AddSingleton<IJSRuntime>(javaScript);
        collection.AddSingleton<IComponentActivator>(activator);
        var realtime = options.NotificationRealtime ?? new NotificationRealtime(
            NullLogger<NotificationRealtime>.Instance);
        var inbox = options.Inbox ?? new NotificationInboxService(
            fixture.Services.GetRequiredService<IServiceScopeFactory>(),
            options.NotificationBroadcaster ?? new RecordingBroadcaster());
        var gate = new CircuitDbGate();
        collection.AddSingleton<INotificationInboxService>(inbox);
        collection.AddSingleton(gate);
        collection.AddSingleton<hotjob.Services.Admin.ICompanyAdminService>(new hotjob.Services.Admin.CompanyAdminService(
            fixture.Db, fixture.CreateAuditService(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<hotjob.Services.Admin.CompanyAdminService>.Instance,
            TimeProvider.System));
        collection.AddSingleton(new NotificationFeed(inbox, gate));
        collection.AddSingleton<INotificationRealtime>(realtime);
        if (options.AdminBroadcastService is not null)
            collection.AddSingleton(options.AdminBroadcastService);
        collection.AddSingleton(TimeProvider.System);
        collection.AddSingleton(options.JobAlertService ?? new StubJobAlertService());
        collection.AddSingleton<IOptions<JobAlertsOptions>>(
            Options.Create(new JobAlertsOptions()));
        collection.AddSingleton<hotjob.Services.Account.IAccountService>(fixture.Service);
        collection.AddSingleton<hotjob.Services.Billing.ICandidatePremiumService>(
            new hotjob.Services.Billing.CandidatePremiumService(fixture.Db, TimeProvider.System));
        collection.AddSingleton<hotjob.Services.Billing.IEntitlementService>(
            new hotjob.Services.Billing.EntitlementService(fixture.Db, TimeProvider.System));
        collection.AddSingleton<hotjob.Services.Billing.IBillingService>(new hotjob.Services.Billing.BillingService(
            fixture.Db,
            new hotjob.Services.Billing.VnPayService(Microsoft.Extensions.Options.Options.Create(new hotjob.Services.Billing.VnPayOptions())),
            Microsoft.Extensions.Options.Options.Create(new hotjob.Services.Billing.BillingOptions()),
            TimeProvider.System,
            NullLogger<hotjob.Services.Billing.BillingService>.Instance));
        collection.AddSingleton<hotjob.Services.Admin.IAdminService>(fixture.CreateAdminService());
        collection.AddSingleton<hotjob.Services.Admin.ICompanyAdminService>(fixture.CreateCompanyAdminService());
        collection.AddSingleton<hotjob.Services.Admin.IAdminBillingService>(new hotjob.Services.Admin.AdminBillingService(
            fixture.Db,
            fixture.CreateAuditService(),
            Microsoft.Extensions.Options.Options.Create(new hotjob.Services.Billing.BillingOptions()),
            new hotjob.Services.Billing.VnPayService(Microsoft.Extensions.Options.Options.Create(new hotjob.Services.Billing.VnPayOptions())),
            NullLogger<hotjob.Services.Admin.AdminBillingService>.Instance));
        collection.AddSingleton<hotjob.Services.Account.EmailChange.IEmailChangeService>(
            hotjob.Tests.EmailChangeTests.EmailChangeServiceTests.CreateService(fixture,
                new hotjob.Tests.EmailChangeTests.EmailChangeServiceTests.CaptureSender()));
        collection.AddSingleton<hotjob.Services.Company.ICompanyService>(new hotjob.Services.Company.CompanyService(
            new hotjob.Repositories.Company.CompanyRepository(fixture.Db), fixture.Db, TimeProvider.System,
            NullLogger<hotjob.Services.Company.CompanyService>.Instance));
        collection.AddScoped<NotificationCircuitState>();
        collection.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        collection.AddOptions();
        collection.AddHttpContextAccessor();
        collection.AddSingleton<PasswordResetCallerContext>();
        collection.AddSingleton<VerificationResendQueue>();
        collection.AddSingleton(sp => new VerificationResendService(
            sp.GetRequiredService<VerificationResendQueue>(), new PasswordResetRateLimiter(TimeProvider.System),
            hotjob.Tests.EmailVerificationTests.PublicBaseUrlTests.Create("https://example.test")));
        var services = collection.BuildServiceProvider();
        var renderer = new AuthUiRenderer(services, services.GetRequiredService<ILoggerFactory>());
        return new(services, renderer, activator, navigation, session, javaScript, fixture, ownsFixture);
    }

    public async Task RenderAsync(Type componentType, ParameterView? parameters = null)
    {
        root = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var rendered = renderer.BeginRenderingComponent(componentType, parameters ?? ParameterView.Empty);
            await rendered.QuiescenceTask;
            return rendered;
        });
    }

    public Task<string> HtmlAsync()
    {
        var current = root ?? throw new InvalidOperationException("No component has been rendered.");
        return renderer.Dispatcher.InvokeAsync(current.ToHtmlString);
    }

    /// <summary>Static renderer does not fire after-render callbacks on its own.</summary>
    public Task AfterRenderAsync(IComponent component) =>
        renderer.Dispatcher.InvokeAsync(() => ((IHandleAfterRender)component).OnAfterRenderAsync());

    /// <summary>Invokes a private component handler through a real EventCallback.</summary>
    public Task InvokeAsync(IComponent component, string methodName, params object?[] arguments) =>
        renderer.Dispatcher.InvokeAsync(() => EventCallback.Factory.Create(component, async () =>
        {
            var method = component.GetType().GetMethod(methodName,
                BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(method);
            if (method.Invoke(component, arguments) is Task task) await task;
        }).InvokeAsync());

    /// <summary>
    /// Waits for a real rendered effect using only state signals already raised by the
    /// operation under test. No extra refresh is requested by the test.
    /// </summary>
    public async Task WaitForHtmlAsync(Func<string, bool> predicate, TimeSpan? timeout = null)
    {
        // 10s proved too tight for a render effect when the full suite runs in parallel.
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(30));
        while (true)
        {
            using var watch = new ChangeWatcher(State);
            // Drain work queued by a signal that arrived before this watcher existed.
            await Dispatcher.InvokeAsync(() => { });
            var html = await HtmlAsync();
            if (predicate(html)) return;

            var remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero)
                throw new TimeoutException("Rendered effect did not appear before the deadline.");

            await watch.Task.WaitAsync(remaining);
            await Dispatcher.InvokeAsync(() => { });
        }
    }

    private sealed class ChangeWatcher : IDisposable
    {
        private readonly NotificationCircuitState state;
        private readonly TaskCompletionSource changed =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ChangeWatcher(NotificationCircuitState state)
        {
            this.state = state;
            state.Changed += OnChanged;
        }

        public Task Task => changed.Task;

        private void OnChanged() => changed.TrySetResult();

        public void Dispose() => state.Changed -= OnChanged;
    }

    public T Single<T>() where T : IComponent => Assert.Single(activator.Components.OfType<T>());

    public T? GetField<T>(IComponent component, string name) => (T?)component.GetType()
        .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(component);

    public void SetField(IComponent component, string name, object? value)
    {
        var field = component.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        field.SetValue(component, value);
    }

    public async ValueTask DisposeAsync()
    {
        await ((IAsyncDisposable)renderer).DisposeAsync();
        await services.DisposeAsync();
        if (ownsFixture) await fixture.DisposeAsync();
    }

    private sealed class CapturingActivator : IComponentActivator
    {
        public List<IComponent> Components { get; } = [];
        public IComponent CreateInstance(Type type)
        {
            var component = (IComponent)Activator.CreateInstance(type)!;
            Components.Add(component);
            return component;
        }
    }

    private sealed class AuthUiRenderer(IServiceProvider services, ILoggerFactory loggerFactory)
        : StaticHtmlRenderer(services, loggerFactory)
    {
        protected override IComponent ResolveComponentForRenderMode(
            Type componentType, int? parentComponentId, IComponentActivator componentActivator,
            IComponentRenderMode renderMode) => componentActivator.CreateInstance(componentType);
    }
}

/// <summary>Records the exact navigation arguments, including forceLoad.</summary>
internal sealed class AuthNavigation : NavigationManager
{
    public AuthNavigation(string uri) => Initialize(uri, uri);

    public List<(string Uri, bool ForceLoad)> Navigations { get; } = [];
    public string? Destination => Navigations.Count > 0 ? Navigations[^1].Uri : null;
    public bool ForceLoad => Navigations.Count > 0 && Navigations[^1].ForceLoad;

    protected override void NavigateToCore(string uri, bool forceLoad) => Navigations.Add((uri, forceLoad));
}

/// <summary>Controllable browser auth helper fake; one handler serves every identifier.</summary>
internal sealed class AuthJavaScript : IJSRuntime
{
    public Func<string, object?[]?, Task<AuthApiResult>> Handler { get; set; } =
        (_, _) => Task.FromResult(new AuthApiResult { Ok = false, Status = 401 });

    /// <summary>When set, successful auth responses are re-issued as real signed tokens
    /// (the circuit sign-in validates them), whatever handler a test installed.</summary>
    public hotjob.Services.Authentication.ITokenService? MintWith { get; set; }

    private AuthApiResult Mint(AuthApiResult result)
    {
        if (MintWith is null || !result.Ok || result.Data is not AuthResponse auth)
            return result;
        var relayUser = new hotjob.Models.Users.ApplicationUser
        {
            Id = auth.UserId, Email = auth.Email, UserName = auth.Email, SecurityStamp = "stamp-1"
        };
        var minted = MintWith.CreateAccessToken(relayUser, auth.Roles.ToList(), out var mintedExpires);
        return new AuthApiResult
        {
            Ok = result.Ok,
            Status = result.Status,
            Data = new AuthResponse(minted, mintedExpires, auth.UserId, auth.Email, auth.Roles, auth.DisplayName)
        };
    }

    public List<string> Calls { get; } = [];
    public int SessionChecks => Calls.Count(id => id == "hotjobAuth.me");
    public int LoginCalls => Calls.Count(id => id == "hotjobAuth.login");
    public int LogoutCalls => Calls.Count(id => id == "hotjobAuth.logout");

    public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
    {
        Calls.Add(identifier);
        try
        {
            var task = Handler(identifier, args);
            return task.IsCompletedSuccessfully
                ? ValueTask.FromResult((TValue)(object)Mint(task.Result))
                : new ValueTask<TValue>(Cast<TValue>(task));
        }
        catch (Exception exception)
        {
            return ValueTask.FromException<TValue>(exception);
        }
    }

    public ValueTask<TValue> InvokeAsync<TValue>(
        string identifier, CancellationToken cancellationToken, object?[]? args) =>
        InvokeAsync<TValue>(identifier, args);

    private async Task<TValue> Cast<TValue>(Task<AuthApiResult> task) =>
        (TValue)(object)Mint(await task);
}

/// <summary>
/// Delegating auth-state provider that can hold the next principal read at a gate,
/// so a test can switch identity while a page operation sits between its fresh
/// principal recheck and its service call. The gated read still delegates to the
/// real provider, so a switch during the gate is observed on release.
/// </summary>
internal sealed class GatedAuthStateProvider : AuthenticationStateProvider
{
    private readonly HotJobAuthStateProvider inner;
    private int armed;
    private int entered;

    public GatedAuthStateProvider(HotJobAuthStateProvider inner)
    {
        this.inner = inner;
        inner.AuthenticationStateChanged += state => NotifyAuthenticationStateChanged(state);
    }

    public TaskCompletionSource Started { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource Release { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Arm() => Volatile.Write(ref armed, 1);

    public override async Task<AuthenticationState> GetAuthenticationStateAsync()
    {
        if (Volatile.Read(ref armed) == 1 && Interlocked.CompareExchange(ref entered, 1, 0) == 0)
        {
            Started.TrySetResult();
            await Release.Task;
        }

        return await inner.GetAuthenticationStateAsync();
    }
}
