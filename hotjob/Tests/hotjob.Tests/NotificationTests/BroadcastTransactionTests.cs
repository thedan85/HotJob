using System.Data.Common;
using System.Reflection;
using hotjob.DTOs.Notifications;
using hotjob.Data;
using hotjob.Models;
using hotjob.Models.Admin;
using hotjob.Models.Users;
using hotjob.Services.Common;
using hotjob.Services.Notifications;
using hotjob.Tests.Support;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using MySqlConnector;

namespace hotjob.Tests.NotificationTests;

/// <summary>
/// Retry, concurrency and failure-window contracts for the transactional broadcast sender.
/// Each competing context owns a separate connection to the same per-test SQLite database.
/// </summary>
public sealed class BroadcastTransactionTests
{
    [Fact]
    public async Task SameKey_ReplaysOriginalResultWithoutReselecting()
    {
        await using var fx = await BroadcastTestSupport.CreateAsync();
        var admin = await BroadcastTestSupport.SignInAdminAsync(fx);
        var recipient = await BroadcastTestSupport.SeedUserAsync(fx, "recipient", AppRoles.Candidate);
        var request = BroadcastTestSupport.Request(requestId: Guid.NewGuid(), audience: "Candidate");
        var firstPush = new RecordingBroadcaster();
        var first = await BroadcastTestSupport.Service(fx, firstPush).SendAsync(request);
        Assert.True(first.Success, string.Join("; ", first.Errors));

        Assert.True((await fx.UserManager.RemoveFromRoleAsync(recipient, AppRoles.Candidate)).Succeeded);
        var retryPush = new RecordingBroadcaster();
        var retry = await BroadcastTestSupport.Service(fx, retryPush).SendAsync(request);

        Assert.True(retry.Success, string.Join("; ", retry.Errors));
        Assert.Equal(first.Data, retry.Data);
        Assert.Single(await fx.Db.NotificationBroadcasts.AsNoTracking().ToListAsync());
        Assert.Single(await fx.Db.AdminAuditLogs.AsNoTracking().ToListAsync());
        Assert.Single(await fx.Db.Notifications.AsNoTracking().ToListAsync());
        Assert.Equal(new[] { recipient.Id }, firstPush.UserIds);
        Assert.Equal(firstPush.UserIds, retryPush.UserIds);
        Assert.True(await fx.Db.Users.AnyAsync(u => u.Id == admin.Id));
    }

    [Fact]
    public async Task SubmicrosecondClock_IsCanonicalizedAcrossFirstResultAndDirectReplay()
    {
        await using var fx = await BroadcastTestSupport.CreateAsync();
        await BroadcastTestSupport.SignInAdminAsync(fx);
        await BroadcastTestSupport.SeedUserAsync(fx, "candidate", AppRoles.Candidate);
        var clock = new FakeTimeProvider(
            new DateTimeOffset(2026, 11, 30, 9, 15, 22, TimeSpan.Zero).AddTicks(1_234_567));
        var request = BroadcastTestSupport.Request();
        var push = new RecordingBroadcaster();

        var first = await BroadcastTestSupport.Service(fx, push, clock).SendAsync(request);

        var canonical = new DateTime(
            clock.UtcNow.Ticks - clock.UtcNow.Ticks % 10, DateTimeKind.Utc);
        Assert.True(first.Success, string.Join("; ", first.Errors));
        Assert.Equal(canonical, first.Data!.CreatedAt);
        Assert.Equal(DateTimeKind.Utc, first.Data!.CreatedAt.Kind);

        var submission = Assert.Single(await fx.Db.NotificationBroadcasts.AsNoTracking().ToListAsync());
        var audit = Assert.Single(await fx.Db.AdminAuditLogs.AsNoTracking().ToListAsync());
        var note = Assert.Single(await fx.Db.Notifications.AsNoTracking().ToListAsync());
        Assert.Equal(canonical.Ticks, submission.CreatedAt.Ticks);
        Assert.Equal(canonical.Ticks, audit.CreatedAt.Ticks);
        Assert.Equal(canonical.Ticks, note.CreatedAt.Ticks);

        var replay = await BroadcastTestSupport.Service(fx, new RecordingBroadcaster(), clock)
            .SendAsync(request);

        Assert.True(replay.Success, string.Join("; ", replay.Errors));
        Assert.Equal(first.Data, replay.Data);
        Assert.Equal(canonical, replay.Data!.CreatedAt);
        Assert.Equal(DateTimeKind.Utc, replay.Data!.CreatedAt.Kind);
    }

    [Theory]
    [InlineData("title")]
    [InlineData("title-case")]
    [InlineData("content")]
    [InlineData("audience")]
    public async Task SameKeyChangedPayload_IsConflict(string change)
    {
        await using var fx = await BroadcastTestSupport.CreateAsync();
        await BroadcastTestSupport.SignInAdminAsync(fx);
        await BroadcastTestSupport.SeedUserAsync(fx, "candidate", AppRoles.Candidate);
        var key = Guid.NewGuid();
        var original = BroadcastTestSupport.Request(requestId: key);
        var changed = BroadcastTestSupport.Request(requestId: key);
        switch (change)
        {
            case "title":
                changed.Title = "Different title";
                break;
            case "title-case":
                changed.Title = original.Title.ToUpperInvariant();
                break;
            case "content":
                changed.Content = "Different body";
                break;
            case "audience":
                changed.Audience = "Candidate";
                break;
            default:
                throw new InvalidOperationException(change);
        }

        var first = await BroadcastTestSupport.Service(fx, new RecordingBroadcaster()).SendAsync(original);
        Assert.True(first.Success, string.Join("; ", first.Errors));
        var retryPush = new RecordingBroadcaster();
        var retry = await BroadcastTestSupport.Service(fx, retryPush).SendAsync(changed);

        Assert.Equal(ServiceErrorType.Conflict, retry.ErrorType);
        Assert.Single(await fx.Db.NotificationBroadcasts.AsNoTracking().ToListAsync());
        Assert.Single(await fx.Db.AdminAuditLogs.AsNoTracking().ToListAsync());
        // "All" excludes pure admins; only the seeded candidate receives a copy.
        Assert.Equal(1, await fx.Db.Notifications.CountAsync());
        Assert.Empty(retryPush.UserIds);
    }

    [Fact]
    public async Task SeparateAdmins_HaveIndependentKeys()
    {
        await using var fx = await BroadcastTestSupport.CreateAsync();
        var firstAdmin = await BroadcastTestSupport.SignInAdminAsync(fx);
        await BroadcastTestSupport.SeedUserAsync(fx, "candidate", AppRoles.Candidate);
        var secondAdmin = await fx.SeedUserAsync($"admin-{Guid.NewGuid():N}@example.com", role: AppRoles.Admin);
        var key = Guid.NewGuid();
        var request = BroadcastTestSupport.Request(requestId: key);
        var firstPush = new RecordingBroadcaster();
        var first = await BroadcastTestSupport.Service(fx, firstPush).SendAsync(request);

        fx.SignInAdmin(secondAdmin.Id, secondAdmin.Email!);
        var secondPush = new RecordingBroadcaster();
        var second = await BroadcastTestSupport.Service(fx, secondPush).SendAsync(request);

        Assert.True(first.Success, string.Join("; ", first.Errors));
        Assert.True(second.Success, string.Join("; ", second.Errors));
        Assert.NotEqual(first.Data!.BroadcastId, second.Data!.BroadcastId);
        Assert.Equal(2, (await fx.Db.NotificationBroadcasts.AsNoTracking().ToListAsync()).Count);
        Assert.Equal(2, (await fx.Db.AdminAuditLogs.AsNoTracking().ToListAsync()).Count);
        Assert.Equal(2, await fx.Db.Notifications.CountAsync());
        Assert.Equal(1, firstPush.UserIds.Count);
        Assert.Equal(1, secondPush.UserIds.Count);
        Assert.Contains(firstAdmin.Id, await fx.Db.NotificationBroadcasts.Select(b => b.AdminUserId).ToListAsync());
    }

    [Fact]
    public async Task ConcurrentSameKey_ClaimsOnce()
    {
        var connectionString = BroadcastTestSupport.NamedConnection();
        await using var seedFx = await TestFixture.CreateAsync(sqliteConnectionString: connectionString);
        var admin = await seedFx.SeedUserAsync($"admin-{Guid.NewGuid():N}@example.com", role: AppRoles.Admin);
        var recipient = await seedFx.SeedUserAsync($"candidate-{Guid.NewGuid():N}@example.com", role: AppRoles.Candidate);
        var request = BroadcastTestSupport.Request(requestId: Guid.NewGuid(), audience: "Candidate");

        await using var winnerFx = await TestFixture.CreateAsync(sqliteConnectionString: connectionString);
        winnerFx.SignInAdmin(admin.Id, admin.Email!);
        var winnerPush = new RecordingBroadcaster();
        ServiceResult<BroadcastResultDto>? winnerResult = null;
        Func<Task> winnerCall = async () =>
            winnerResult = await BroadcastTestSupport.Service(winnerFx, winnerPush).SendAsync(request);

        var race = new RunOnceOnTransactionStartInterceptor(winnerCall);
        await using var loserFx = await TestFixture.CreateAsync(
            services => services.AddDbContext<ApplicationDbContext>(options => options.AddInterceptors(race)),
            connectionString);
        loserFx.SignInAdmin(admin.Id, admin.Email!);
        var loserPush = new RecordingBroadcaster();
        race.Arm();

        var loserResult = await BroadcastTestSupport.Service(loserFx, loserPush).SendAsync(request);

        Assert.Equal(1, race.Runs);
        Assert.NotNull(winnerResult);
        Assert.True(winnerResult!.Success, string.Join("; ", winnerResult.Errors));
        Assert.True(loserResult.Success || loserResult.ErrorType == ServiceErrorType.Conflict);
        Assert.Single(await loserFx.Db.NotificationBroadcasts.AsNoTracking().ToListAsync());
        Assert.Single(await loserFx.Db.AdminAuditLogs.AsNoTracking().ToListAsync());
        var copies = await loserFx.Db.Notifications.AsNoTracking().ToListAsync();
        Assert.Equal(new[] { recipient.Id }, copies.Select(c => c.UserId));
        Assert.Equal(new[] { recipient.Id }, winnerPush.UserIds);
        if (loserResult.Success)
        {
            // Replay after a lost ack re-pushes to the persisted recipients (L60).
            Assert.Equal(new[] { recipient.Id }, loserPush.UserIds);
        }
        else
        {
            Assert.Empty(loserPush.UserIds);
        }
    }

    [Fact]
    public async Task UncommittedSameKeyClaim_ReturnsConflictAndSameKeyRetryResolves()
    {
        var connectionString = BroadcastTestSupport.NamedConnection() + ";Default Timeout=1";
        await using var fx = await TestFixture.CreateAsync(sqliteConnectionString: connectionString);
        var admin = await BroadcastTestSupport.SignInAdminAsync(fx);
        var request = BroadcastTestSupport.Request();

        // A real second connection holds the same claim uncommitted, with no sleeps.
        await using var locker = new ApplicationDbContext(
            new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connectionString).Options);
        await using var transaction = await locker.Database.BeginTransactionAsync();
        locker.NotificationBroadcasts.Add(new NotificationBroadcast
        {
            AdminUserId = admin.Id,
            RequestId = request.RequestId,
            Audience = request.Audience,
            Title = request.Title,
            Content = request.Content,
            CreatedAt = BroadcastTestSupport.Clock.UtcDateTime
        });
        await locker.SaveChangesAsync();
        var push = new RecordingBroadcaster();

        var result = await BroadcastTestSupport.Service(fx, push).SendAsync(request);

        Assert.Equal(ServiceErrorType.Conflict, result.ErrorType);
        Assert.Contains("in flight", string.Join(" ", result.Errors), StringComparison.OrdinalIgnoreCase);
        Assert.Empty(push.UserIds);
        Assert.Single(await locker.NotificationBroadcasts.AsNoTracking().ToListAsync());
        Assert.Empty(await locker.AdminAuditLogs.AsNoTracking().ToListAsync());
        Assert.Empty(await locker.Notifications.AsNoTracking().ToListAsync());

        await transaction.CommitAsync();
        var retryPush = new RecordingBroadcaster();
        var retry = await BroadcastTestSupport.Service(fx, retryPush).SendAsync(request);

        Assert.True(retry.Success, string.Join("; ", retry.Errors));
        Assert.Equal(0, retry.Data!.RecipientCount);
        Assert.Single(await fx.Db.NotificationBroadcasts.AsNoTracking().ToListAsync());
        Assert.Empty(await fx.Db.AdminAuditLogs.AsNoTracking().ToListAsync());
        Assert.Empty(await fx.Db.Notifications.AsNoTracking().ToListAsync());
        Assert.Empty(retryPush.UserIds);
    }

    [Fact]
    public async Task RecipientForeignKeyFailure_RollsBackEverything()
    {
        var corruption = new CorruptRecipientInterceptor();
        await using var fx = await BroadcastTestSupport.CreateAsync(
            services => services.AddDbContext<ApplicationDbContext>(options => options.AddInterceptors(corruption)));
        await BroadcastTestSupport.SignInAdminAsync(fx);
        await BroadcastTestSupport.SeedUserAsync(fx, "candidate", AppRoles.Candidate);
        var push = new RecordingBroadcaster();
        corruption.Arm();

        await Assert.ThrowsAnyAsync<DbUpdateException>(
            () => BroadcastTestSupport.Service(fx, push).SendAsync(BroadcastTestSupport.Request(audience: "Candidate")));

        await BroadcastTestSupport.AssertNoBroadcastRowsAsync(fx);
        Assert.Empty(push.UserIds);
    }

    [Fact]
    public async Task AuditInsertFailure_RollsBackEverything()
    {
        await using var fx = await BroadcastTestSupport.CreateAsync();
        await BroadcastTestSupport.SignInAdminAsync(fx);
        await BroadcastTestSupport.SeedUserAsync(fx, "candidate", AppRoles.Candidate);
        await fx.Db.Database.ExecuteSqlRawAsync(
            "CREATE TRIGGER fail_broadcast_audit BEFORE INSERT ON AdminAuditLogs BEGIN SELECT RAISE(ABORT, 'audit unavailable'); END");
        var push = new RecordingBroadcaster();

        await Assert.ThrowsAnyAsync<DbUpdateException>(
            () => BroadcastTestSupport.Service(fx, push).SendAsync(BroadcastTestSupport.Request(audience: "Candidate")));

        await BroadcastTestSupport.AssertNoBroadcastRowsAsync(fx);
        Assert.Empty(push.UserIds);
    }

    [Fact]
    public async Task IdentitySwitchAfterCapture_KeepsOriginalActor()
    {
        var switcher = new SwitchIdentityOnClaimInterceptor();
        await using var fx = await BroadcastTestSupport.CreateAsync(
            services => services.AddDbContext<ApplicationDbContext>(options => options.AddInterceptors(switcher)));
        var staleEmail = $"stale-{Guid.NewGuid():N}@example.com";
        var admin = await fx.SeedUserAsync($"admin-a-{Guid.NewGuid():N}@example.com", "Str0ng!Pass1", AppRoles.Admin);
        var otherAdmin = await fx.SeedUserAsync($"admin-b-{Guid.NewGuid():N}@example.com", "Str0ng!Pass1", AppRoles.Admin);
        fx.HttpContextAccessor.HttpContext = new DefaultHttpContext
        {
            User = BroadcastTestSupport.Principal(admin.Id, staleEmail, AppRoles.Admin)
        };
        switcher.OnFirstClaim = () => fx.SignInAdmin(otherAdmin.Id, otherAdmin.Email!);
        await BroadcastTestSupport.SeedUserAsync(fx, "candidate", AppRoles.Candidate);

        var result = await BroadcastTestSupport.Service(fx, new RecordingBroadcaster())
            .SendAsync(BroadcastTestSupport.Request(audience: "All"));

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal(1, switcher.Runs);
        var submission = Assert.Single(await fx.Db.NotificationBroadcasts.AsNoTracking().ToListAsync());
        var audit = Assert.Single(await fx.Db.AdminAuditLogs.AsNoTracking().ToListAsync());
        Assert.Equal(admin.Id, submission.AdminUserId);
        Assert.Equal(admin.Id, audit.AdminUserId);
        Assert.Equal(admin.Email, audit.AdminEmail);
        Assert.NotEqual(staleEmail, audit.AdminEmail);
    }

    [Fact]
    public async Task CommitAcknowledgementLost_ResolvesBySameKey()
    {
        var lostAck = new ThrowAfterCommitInterceptor();
        await using var fx = await BroadcastTestSupport.CreateAsync(
            services => services.AddDbContext<ApplicationDbContext>(options => options.AddInterceptors(lostAck)));
        await BroadcastTestSupport.SignInAdminAsync(fx);
        var recipient = await BroadcastTestSupport.SeedUserAsync(fx, "candidate", AppRoles.Candidate);
        var request = BroadcastTestSupport.Request(requestId: Guid.NewGuid(), audience: "Candidate");
        lostAck.Arm();
        var firstPush = new RecordingBroadcaster();

        var first = await BroadcastTestSupport.Service(fx, firstPush).SendAsync(request);

        Assert.Equal(ServiceErrorType.Conflict, first.ErrorType);
        Assert.Contains("unknown", string.Join(" ", first.Errors), StringComparison.OrdinalIgnoreCase);
        Assert.Empty(firstPush.UserIds);
        Assert.Single(await fx.Db.NotificationBroadcasts.AsNoTracking().ToListAsync());
        Assert.Single(await fx.Db.AdminAuditLogs.AsNoTracking().ToListAsync());
        Assert.Single(await fx.Db.Notifications.AsNoTracking().ToListAsync());

        var retryPush = new RecordingBroadcaster();
        var retry = await BroadcastTestSupport.Service(fx, retryPush).SendAsync(request);

        Assert.True(retry.Success, string.Join("; ", retry.Errors));
        Assert.Single(await fx.Db.NotificationBroadcasts.AsNoTracking().ToListAsync());
        Assert.Single(await fx.Db.AdminAuditLogs.AsNoTracking().ToListAsync());
        Assert.Single(await fx.Db.Notifications.AsNoTracking().ToListAsync());
        Assert.Equal(new[] { recipient.Id }, retryPush.UserIds);
    }

    [Theory]
    [InlineData("throws")]
    [InlineData("cancels")]
    public async Task PostCommitPushFailure_DoesNotRollback(string failure)
    {
        await using var fx = await BroadcastTestSupport.CreateAsync();
        await BroadcastTestSupport.SignInAdminAsync(fx);
        await BroadcastTestSupport.SeedUserAsync(fx, "candidate", AppRoles.Candidate);
        var push = new FailingBroadcaster(failure == "cancels");

        var result = await BroadcastTestSupport.Service(fx, push)
            .SendAsync(BroadcastTestSupport.Request(audience: "Candidate"));

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal(1, push.Attempts);
        Assert.Single(await fx.Db.NotificationBroadcasts.AsNoTracking().ToListAsync());
        Assert.Single(await fx.Db.AdminAuditLogs.AsNoTracking().ToListAsync());
        Assert.Single(await fx.Db.Notifications.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task FailedClaim_DoesNotClearCallerTrackedEntity()
    {
        await using var fx = await BroadcastTestSupport.CreateAsync();
        var admin = await BroadcastTestSupport.SignInAdminAsync(fx);
        var key = Guid.NewGuid();
        fx.Db.NotificationBroadcasts.Add(new NotificationBroadcast
        {
            AdminUserId = admin.Id,
            RequestId = key,
            Audience = "All",
            Title = "Original",
            Content = "Original body",
            RecipientCount = 1,
            CreatedAt = BroadcastTestSupport.Clock.UtcDateTime
        });
        await fx.Db.SaveChangesAsync();

        var company = new CompanyProfile
        {
            CompanyName = "Caller tracked",
            Status = CompanyStatus.Approved
        };
        fx.Db.CompanyProfiles.Add(company);
        await fx.Db.SaveChangesAsync();
        company.CompanyName = "Caller changed, not saved";

        var result = await BroadcastTestSupport.Service(fx, new RecordingBroadcaster())
            .SendAsync(BroadcastTestSupport.Request(
                requestId: key, title: "Original", content: "Original body"));

        Assert.True(result.Success, string.Join("; ", result.Errors));
        var entry = fx.Db.Entry(company);
        Assert.Equal(EntityState.Modified, entry.State);
        Assert.True(entry.Property(c => c.CompanyName).IsModified);
        Assert.Single(await fx.Db.NotificationBroadcasts.AsNoTracking().ToListAsync());
        Assert.Empty(await fx.Db.AdminAuditLogs.AsNoTracking().ToListAsync());
        Assert.Empty(await fx.Db.Notifications.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task ClaimSave_LockWaitInsidePomeloTransientWrapper_ReturnsSameKeyConflict()
    {
        var storage = MySqlError(
            MySqlErrorCode.LockWaitTimeout, "Lock wait timeout exceeded; try restarting transaction");
        var claimFailure = new InvalidOperationException(
            "An exception has been raised that is likely due to a transient failure. " +
            "Consider enabling transient error resiliency by adding 'EnableRetryOnFailure()' to the 'UseMySql' call.",
            new DbUpdateException(
                "An error occurred while saving the entity changes. See the inner exception for details.", storage));
        var thrower = new ThrowOnClaimInterceptor(claimFailure);
        await using var fx = await BroadcastTestSupport.CreateAsync(
            services => services.AddDbContext<ApplicationDbContext>(options => options.AddInterceptors(thrower)));
        await BroadcastTestSupport.SignInAdminAsync(fx);
        var push = new RecordingBroadcaster();
        thrower.Arm();

        var result = await BroadcastTestSupport.Service(fx, push).SendAsync(BroadcastTestSupport.Request());

        Assert.Equal(ServiceErrorType.Conflict, result.ErrorType);
        var errors = string.Join(" ", result.Errors);
        Assert.Contains("in flight", errors, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("same RequestId", errors, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(push.UserIds);
        await BroadcastTestSupport.AssertNoBroadcastRowsAsync(fx);
    }

    [Fact]
    public async Task ClaimSave_ClientCommandTimeout_ReturnsSameKeyConflict()
    {
        var interrupted = MySqlError(MySqlErrorCode.QueryInterrupted, "Query execution was interrupted");
        var timeout = MySqlError(
            MySqlErrorCode.CommandTimeoutExpired,
            "The Command Timeout expired before the operation completed.",
            interrupted);
        var claimFailure = new DbUpdateException(
            "An error occurred while saving the entity changes. See the inner exception for details.", timeout);
        var thrower = new ThrowOnClaimInterceptor(claimFailure);
        await using var fx = await BroadcastTestSupport.CreateAsync(
            services => services.AddDbContext<ApplicationDbContext>(options => options.AddInterceptors(thrower)));
        await BroadcastTestSupport.SignInAdminAsync(fx);
        var push = new RecordingBroadcaster();
        thrower.Arm();

        var result = await BroadcastTestSupport.Service(fx, push).SendAsync(BroadcastTestSupport.Request());

        Assert.Equal(ServiceErrorType.Conflict, result.ErrorType);
        var errors = string.Join(" ", result.Errors);
        Assert.Contains("in flight", errors, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("same RequestId", errors, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(push.UserIds);
        await BroadcastTestSupport.AssertNoBroadcastRowsAsync(fx);
    }

    [Fact]
    public async Task ClaimSave_UnrelatedInterruptedQuery_PropagatesWithoutConflict()
    {
        var interrupted = MySqlError(MySqlErrorCode.QueryInterrupted, "Query execution was interrupted");
        var claimFailure = new DbUpdateException(
            "An error occurred while saving the entity changes. See the inner exception for details.", interrupted);
        var thrower = new ThrowOnClaimInterceptor(claimFailure);
        await using var fx = await BroadcastTestSupport.CreateAsync(
            services => services.AddDbContext<ApplicationDbContext>(options => options.AddInterceptors(thrower)));
        await BroadcastTestSupport.SignInAdminAsync(fx);
        var push = new RecordingBroadcaster();
        thrower.Arm();

        await Assert.ThrowsAsync<DbUpdateException>(() =>
            BroadcastTestSupport.Service(fx, push).SendAsync(BroadcastTestSupport.Request()));

        Assert.Empty(push.UserIds);
        await BroadcastTestSupport.AssertNoBroadcastRowsAsync(fx);
    }

    [Fact]
    public async Task ClaimSave_CallerCancellation_PropagatesWithoutConflictOrReplay()
    {
        using var cancel = new CancellationTokenSource();
        var thrower = new CancelOnClaimInterceptor(cancel);
        await using var fx = await BroadcastTestSupport.CreateAsync(
            services => services.AddDbContext<ApplicationDbContext>(options => options.AddInterceptors(thrower)));
        await BroadcastTestSupport.SignInAdminAsync(fx);
        var push = new RecordingBroadcaster();
        thrower.Arm();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            BroadcastTestSupport.Service(fx, push).SendAsync(BroadcastTestSupport.Request(), cancel.Token));

        Assert.Empty(push.UserIds);
        await BroadcastTestSupport.AssertNoBroadcastRowsAsync(fx);
    }

    // MySqlConnector keeps its MySqlException constructors internal; build the real provider type
    // with reflection so tests exercise exact error codes rather than message text.
    private static MySqlException MySqlError(MySqlErrorCode code, string message, Exception? inner = null)
    {
        var types = inner is null
            ? new[] { typeof(MySqlErrorCode), typeof(string) }
            : new[] { typeof(MySqlErrorCode), typeof(string), typeof(Exception) };
        var constructor = typeof(MySqlException).GetConstructor(
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public,
            binder: null,
            types: types,
            modifiers: null) ?? throw new InvalidOperationException("MySqlException constructor unavailable");
        var arguments = inner is null ? new object[] { code, message } : new object[] { code, message, inner };
        return (MySqlException)constructor.Invoke(arguments);
    }

    private sealed class ThrowOnClaimInterceptor(Exception failure) : SaveChangesInterceptor
    {
        private int armed;

        public void Arm() => Interlocked.Exchange(ref armed, 1);

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref armed) == 1
                && eventData.Context!.ChangeTracker.Entries<NotificationBroadcast>()
                    .Any(entry => entry.State == EntityState.Added)
                && Interlocked.CompareExchange(ref armed, 0, 1) == 1)
                throw failure;

            return ValueTask.FromResult(result);
        }
    }

    private sealed class CancelOnClaimInterceptor(CancellationTokenSource cancel) : SaveChangesInterceptor
    {
        private int armed;

        public void Arm() => Interlocked.Exchange(ref armed, 1);

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref armed) == 1
                && eventData.Context!.ChangeTracker.Entries<NotificationBroadcast>()
                    .Any(entry => entry.State == EntityState.Added)
                && Interlocked.CompareExchange(ref armed, 0, 1) == 1)
            {
                cancel.Cancel();
                throw new OperationCanceledException(cancel.Token);
            }

            return ValueTask.FromResult(result);
        }
    }

    private sealed class RunOnceOnTransactionStartInterceptor(Func<Task> action) : DbTransactionInterceptor
    {
        private int armed;

        public int Runs { get; private set; }

        public void Arm() => Interlocked.Exchange(ref armed, 1);

        public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
            DbConnection connection,
            TransactionStartingEventData eventData,
            InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref armed, 0) == 1)
            {
                Runs++;
                await action();
            }

            return result;
        }
    }

    private sealed class CorruptRecipientInterceptor : SaveChangesInterceptor
    {
        private int armed;

        public void Arm() => Interlocked.Exchange(ref armed, 1);

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.CompareExchange(ref armed, 0, 0) == 1)
            {
                var lost = eventData.Context!.ChangeTracker.Entries<Notification>()
                    .FirstOrDefault(e => e.State == EntityState.Added);
                if (lost is not null)
                    lost.Entity.UserId = $"gone-{Guid.NewGuid():N}";
            }

            return ValueTask.FromResult(result);
        }
    }

    private sealed class SwitchIdentityOnClaimInterceptor : SaveChangesInterceptor
    {
        public int Runs { get; private set; }
        public Action? OnFirstClaim { get; set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<NotificationBroadcast>()
                .Any(e => e.State == EntityState.Added))
            {
                Runs++;
                var callback = OnFirstClaim;
                OnFirstClaim = null;
                callback?.Invoke();
            }

            return ValueTask.FromResult(result);
        }
    }

    private sealed class ThrowAfterCommitInterceptor : DbTransactionInterceptor
    {
        private int armed;

        public void Arm() => Interlocked.Exchange(ref armed, 1);

        public override Task TransactionCommittedAsync(
            DbTransaction transaction,
            TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref armed, 0) == 1)
                throw new InvalidOperationException("Commit acknowledgement lost.");

            return Task.CompletedTask;
        }
    }

    private sealed class FailingBroadcaster(bool canceled) : INotificationBroadcaster
    {
        public int Attempts { get; private set; }

        public Task NotifyAsync(string userId, string title, CancellationToken cancellationToken = default)
        {
            Attempts++;
            if (canceled)
                throw new OperationCanceledException();

            throw new InvalidOperationException("Push transport unavailable.");
        }
    }
}
