using System.Data.Common;
using hotjob.Data;
using hotjob.Models;
using hotjob.Models.Users;
using hotjob.Services.Common;
using hotjob.Services.Notifications;
using hotjob.Tests.Support;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace hotjob.Tests.NotificationTests;

/// <summary>
/// Shared inbox: active-user ownership, paging, read actions, and per-operation
/// database scopes. JobAlert rows stay on their dedicated page.
/// </summary>
public sealed class NotificationInboxTests
{
    private static readonly DateTime Stamp = new(2026, 1, 1, 9, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task List_UsesUserOwnershipNotProfiles()
    {
        await using var fx = await TestFixture.CreateAsync();
        var company = new CompanyProfile { CompanyName = "Acme", Status = CompanyStatus.Approved };
        fx.Db.CompanyProfiles.Add(company);
        await fx.Db.SaveChangesAsync();

        var foreign = await fx.SeedUserAsync("foreign@example.com", "Str0ng!Pass1", AppRoles.Candidate);
        fx.Db.Notifications.Add(new Notification { UserId = foreign.Id, Title = "Foreign", CreatedAt = Stamp });
        await fx.Db.SaveChangesAsync();

        async Task AssertInboxAsync(ApplicationUser user)
        {
            var first = new Notification { UserId = user.Id, Title = "First", CreatedAt = Stamp };
            var second = new Notification { UserId = user.Id, Title = "Second", CreatedAt = Stamp };
            var legacy = new Notification { UserId = user.Id, Title = "Legacy", CreatedAt = Stamp };
            var alert = new Notification
            {
                UserId = user.Id,
                Title = "Alert",
                Kind = NotificationKinds.JobAlert,
                CreatedAt = Stamp
            };
            fx.Db.Notifications.AddRange(first, second, legacy, alert);
            await fx.Db.SaveChangesAsync();

            var result = await CreateService(fx, new RecordingBroadcaster()).ListAsync(user.Id, 1, 20);

            Assert.True(result.Success, string.Join("; ", result.Errors));
            var expectedIdsDescending = new[] { first.Id, second.Id, legacy.Id }.OrderByDescending(id => id);
            Assert.Equal(expectedIdsDescending, result.Data!.Items.Select(item => item.Id));
            Assert.Equal(3, result.Data.TotalCount);
            Assert.DoesNotContain(result.Data.Items, item => item.Id == alert.Id || item.Title == "Foreign");
        }

        var employerOnly = await fx.SeedUserAsync("employer@example.com", "Str0ng!Pass1", AppRoles.Employer);
        await AddEmployerProfileAsync(fx, employerOnly, company);
        await AssertInboxAsync(employerOnly);

        var candidate = await fx.SeedUserAsync("candidate@example.com", "Str0ng!Pass1", AppRoles.Candidate);
        fx.Db.Candidates.Add(new Candidate { UserId = candidate.Id, FullName = "Candidate" });
        await fx.Db.SaveChangesAsync();
        await AssertInboxAsync(candidate);

        var dual = await fx.SeedUserAsync("dual@example.com", "Str0ng!Pass1", AppRoles.Candidate);
        await EnsureRoleAsync(fx, AppRoles.Employer);
        Assert.True((await fx.UserManager.AddToRoleAsync(dual, AppRoles.Employer)).Succeeded);
        fx.Db.Candidates.Add(new Candidate { UserId = dual.Id, FullName = "Dual" });
        await fx.Db.SaveChangesAsync();
        await AddEmployerProfileAsync(fx, dual, company);
        await AssertInboxAsync(dual);

        var admin = await fx.SeedUserAsync("admin@example.com", "Str0ng!Pass1", AppRoles.Admin);
        await AssertInboxAsync(admin);

        var rejected = await fx.SeedUserAsync("rejected@example.com", "Str0ng!Pass1", AppRoles.Employer);
        await AddEmployerProfileAsync(fx, rejected, company, MembershipStatus.Rejected);
        await AssertInboxAsync(rejected);

        var inactive = await fx.SeedUserAsync("inactive@example.com", "Str0ng!Pass1", AppRoles.Employer);
        await AddEmployerProfileAsync(fx, inactive, company, MembershipStatus.Active, isActive: false);
        await AssertInboxAsync(inactive);
    }

    [Fact]
    public async Task List_ClampsWithoutOverflow()
    {
        await using var fx = await TestFixture.CreateAsync();
        var user = await fx.SeedUserAsync("clamp@example.com");
        for (var index = 0; index < 3; index++)
        {
            fx.Db.Notifications.Add(new Notification
            {
                UserId = user.Id,
                Title = $"Note {index}",
                CreatedAt = Stamp.AddMinutes(index)
            });
        }
        await fx.Db.SaveChangesAsync();
        var service = CreateService(fx, new RecordingBroadcaster());

        var first = await service.ListAsync(user.Id, -1, 0);
        Assert.True(first.Success, string.Join("; ", first.Errors));
        Assert.Equal(1, first.Data!.Page);
        Assert.Equal(1, first.Data.PageSize);
        Assert.Single(first.Data.Items);

        var wide = await service.ListAsync(user.Id, 1, 101);
        Assert.Equal(100, wide.Data!.PageSize);

        var huge = await service.ListAsync(user.Id, int.MaxValue, 100);
        Assert.True(huge.Success, string.Join("; ", huge.Errors));
        Assert.Empty(huge.Data!.Items);
        Assert.Equal(3, huge.Data.TotalCount);

        var emptyUser = await fx.SeedUserAsync("empty@example.com");
        var empty = await service.ListAsync(emptyUser.Id, 1, 20);
        Assert.True(empty.Success, string.Join("; ", empty.Errors));
        Assert.Empty(empty.Data!.Items);
        Assert.Equal(0, empty.Data.TotalCount);
    }

    [Fact]
    public async Task Read_IsOwnedIdempotentAndExcludesJobAlert()
    {
        await using var fx = await TestFixture.CreateAsync();
        var user = await fx.SeedUserAsync("reader@example.com");
        var other = await fx.SeedUserAsync("other-reader@example.com");
        var own = new Notification { UserId = user.Id, Title = "Own" };
        var foreign = new Notification { UserId = other.Id, Title = "Foreign" };
        var alert = new Notification
        {
            UserId = user.Id,
            Title = "Alert",
            Kind = NotificationKinds.JobAlert
        };
        fx.Db.Notifications.AddRange(own, foreign, alert);
        await fx.Db.SaveChangesAsync();
        var push = new RecordingBroadcaster();
        var service = CreateService(fx, push);

        var first = await service.MarkReadAsync(user.Id, own.Id);
        var second = await service.MarkReadAsync(user.Id, own.Id);
        var foreignResult = await service.MarkReadAsync(user.Id, foreign.Id);
        var missing = await service.MarkReadAsync(user.Id, int.MaxValue);
        var alertResult = await service.MarkReadAsync(user.Id, alert.Id);

        Assert.True(first.Success, string.Join("; ", first.Errors));
        Assert.True(first.Data!.IsRead);
        Assert.True(second.Success, string.Join("; ", second.Errors));
        Assert.True(second.Data!.IsRead);
        Assert.Equal(ServiceErrorType.NotFound, foreignResult.ErrorType);
        Assert.Equal(ServiceErrorType.NotFound, missing.ErrorType);
        Assert.Equal(ServiceErrorType.NotFound, alertResult.ErrorType);
        Assert.False(alert.IsRead);
        Assert.Single(push.UserIds);
        Assert.All(push.UserIds, id => Assert.Equal(user.Id, id));
        Assert.True(await fx.Db.Notifications.AsNoTracking()
            .Where(note => note.Id == own.Id)
            .Select(note => note.IsRead)
            .SingleAsync());
    }

    [Fact]
    public async Task MarkRead_ConcurrentDeleteAfterUpdate_ReturnsNotFoundAndPublishes()
    {
        var connectionString = $"Data Source=notification-delete-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        var interceptor = new DeleteAfterUpdateInterceptor(connectionString);
        await using var fx = await TestFixture.CreateAsync(
            services => services.AddDbContext<ApplicationDbContext>(
                options => options.AddInterceptors(interceptor)),
            connectionString);
        var user = await fx.SeedUserAsync("delete-race@example.com");
        var note = new Notification { UserId = user.Id, Title = "Vanishing" };
        fx.Db.Notifications.Add(note);
        await fx.Db.SaveChangesAsync();
        interceptor.NotificationId = note.Id;
        var push = new RecordingBroadcaster();
        var service = CreateService(fx, push);

        var result = await service.MarkReadAsync(user.Id, note.Id);

        Assert.Equal(ServiceErrorType.NotFound, result.ErrorType);
        Assert.Equal(1, interceptor.AffectedRows);
        Assert.Single(push.UserIds);
        Assert.False(await fx.Db.Notifications.AsNoTracking().AnyAsync(row => row.Id == note.Id));
    }

    [Fact]
    public async Task AllOperations_RejectDisabledOrMissingUser()
    {
        await using var fx = await TestFixture.CreateAsync();
        var push = new RecordingBroadcaster();
        var service = CreateService(fx, push);
        var counter = 0;

        foreach (var delete in new[] { false, true })
        {
            foreach (var name in new[] { "list", "count", "read", "read-all" })
            {
                var user = await fx.SeedUserAsync($"reject-{counter++}@example.com");
                var note = new Notification { UserId = user.Id, Title = "Own" };
                fx.Db.Notifications.Add(note);
                await fx.Db.SaveChangesAsync();

                Func<Task<ServiceResult>> run = name switch
                {
                    "list" => async () => await service.ListAsync(user.Id, 1, 20),
                    "count" => async () => await service.UnreadCountAsync(user.Id),
                    "read" => async () => await service.MarkReadAsync(user.Id, note.Id),
                    _ => async () => await service.MarkAllReadAsync(user.Id)
                };

                push.UserIds.Clear();
                var initial = await run();
                Assert.True(initial.Success, $"{name}: {string.Join("; ", initial.Errors)}");

                push.UserIds.Clear();
                if (delete)
                {
                    fx.Db.Users.Remove(user);
                }
                else
                {
                    user.IsActive = false;
                }
                await fx.Db.SaveChangesAsync();

                var rejected = await run();
                Assert.False(rejected.Success, name);
                Assert.Equal(ServiceErrorType.Unauthorized, rejected.ErrorType);
                Assert.Empty(push.UserIds);
            }
        }
    }

    [Fact]
    public async Task MarkAll_LaterInsertRemainsUnread()
    {
        await using var fx = await TestFixture.CreateAsync();
        var user = await fx.SeedUserAsync("mark-all@example.com");
        var initial = new Notification { UserId = user.Id, Title = "Initial" };
        var jobAlert = new Notification
        {
            UserId = user.Id,
            Title = "Alert",
            Kind = NotificationKinds.JobAlert
        };
        fx.Db.Notifications.AddRange(initial, jobAlert);
        await fx.Db.SaveChangesAsync();
        var push = new RecordingBroadcaster();
        var service = CreateService(fx, push);

        var first = await service.MarkAllReadAsync(user.Id);
        var repeat = await service.MarkAllReadAsync(user.Id);
        Assert.Equal(1, first.Data);
        Assert.Equal(0, repeat.Data);
        Assert.Single(push.UserIds);

        var later = new Notification { UserId = user.Id, Title = "Later" };
        fx.Db.Notifications.Add(later);
        await fx.Db.SaveChangesAsync();

        var unread = await service.UnreadCountAsync(user.Id);
        Assert.Equal(1, unread.Data);
        Assert.False(later.IsRead);
        Assert.False(jobAlert.IsRead);
        Assert.False(await fx.Db.Notifications.AsNoTracking()
            .Where(note => note.Id == jobAlert.Id)
            .Select(note => note.IsRead)
            .SingleAsync());
    }

    [Fact]
    public async Task InboxOperations_UseFreshDisposedScopes()
    {
        var interceptor = new RecordingCommandInterceptor();
        var connectionString = $"Data Source=notification-test-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        await using var fx = await TestFixture.CreateAsync(
            services => services.AddDbContext<ApplicationDbContext>(
                options => options.AddInterceptors(interceptor)),
            connectionString);
        var user = await fx.SeedUserAsync("scopes@example.com");
        var note = new Notification { UserId = user.Id, Title = "Scoped" };
        fx.Db.Notifications.Add(note);
        await fx.Db.SaveChangesAsync();

        var callerConnection = fx.Db.Database.GetDbConnection();
        var observer = new ObservingScopeFactory(fx.Services.GetRequiredService<IServiceScopeFactory>());
        var service = new NotificationInboxService(observer, new RecordingBroadcaster());
        var usedConnections = new List<DbConnection>();

        async Task AssertFreshAsync(Func<Task> operation)
        {
            interceptor.Clear();
            var disposedBefore = observer.DisposedCount;

            await operation();

            Assert.Equal(disposedBefore + 1, observer.DisposedCount);
            var connections = interceptor.Connections.Distinct().ToArray();
            Assert.Single(connections);
            Assert.NotSame(callerConnection, connections[0]);
            Assert.DoesNotContain(connections[0], usedConnections);
            usedConnections.Add(connections[0]);
        }

        await AssertFreshAsync(async () =>
            Assert.True((await service.ListAsync(user.Id, 1, 20)).Success));
        await AssertFreshAsync(async () =>
            Assert.True((await service.UnreadCountAsync(user.Id)).Success));
        await AssertFreshAsync(async () =>
            Assert.True((await service.MarkReadAsync(user.Id, note.Id)).Success));
        await AssertFreshAsync(async () =>
            Assert.True((await service.MarkAllReadAsync(user.Id)).Success));
    }

    private static NotificationInboxService CreateService(
        TestFixture fx,
        INotificationBroadcaster broadcaster,
        IServiceScopeFactory? scopes = null) =>
        new(scopes ?? fx.Services.GetRequiredService<IServiceScopeFactory>(), broadcaster);

    private static async Task AddEmployerProfileAsync(
        TestFixture fx,
        ApplicationUser user,
        CompanyProfile company,
        MembershipStatus membership = MembershipStatus.Active,
        bool isActive = true)
    {
        fx.Db.Employers.Add(new Employer
        {
            UserId = user.Id,
            CompanyProfileId = company.Id,
            FullName = user.UserName ?? user.Id,
            MembershipStatus = membership,
            IsActive = isActive
        });
        await fx.Db.SaveChangesAsync();
    }

    private static async Task EnsureRoleAsync(TestFixture fx, string role)
    {
        if (!await fx.RoleManager.RoleExistsAsync(role))
        {
            Assert.True((await fx.RoleManager.CreateAsync(new IdentityRole(role))).Succeeded);
        }
    }

    private sealed class DeleteAfterUpdateInterceptor(string connectionString) : DbCommandInterceptor
    {
        public int NotificationId { get; set; }
        public int AffectedRows { get; private set; }

        public override async ValueTask<int> NonQueryExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            int result,
            CancellationToken cancellationToken = default)
        {
            if (AffectedRows == 0
                && NotificationId != 0
                && command.CommandText.Contains("UPDATE", StringComparison.OrdinalIgnoreCase)
                && result > 0)
            {
                AffectedRows = result;
                await using var db = new ApplicationDbContext(
                    new DbContextOptionsBuilder<ApplicationDbContext>()
                        .UseSqlite(connectionString)
                        .Options);
                await db.Notifications
                    .Where(notification => notification.Id == NotificationId)
                    .ExecuteDeleteAsync(cancellationToken);
            }

            return result;
        }
    }

    private sealed class RecordingCommandInterceptor : DbCommandInterceptor
    {
        private readonly List<DbConnection> _connections = [];

        public IReadOnlyList<DbConnection> Connections
        {
            get
            {
                lock (_connections) return _connections.ToArray();
            }
        }

        public void Clear()
        {
            lock (_connections) _connections.Clear();
        }

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result)
        {
            Record(command);
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Record(command);
            return ValueTask.FromResult(result);
        }

        public override InterceptionResult<object> ScalarExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<object> result)
        {
            Record(command);
            return result;
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<object> result,
            CancellationToken cancellationToken = default)
        {
            Record(command);
            return ValueTask.FromResult(result);
        }

        public override InterceptionResult<int> NonQueryExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result)
        {
            Record(command);
            return result;
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            Record(command);
            return ValueTask.FromResult(result);
        }

        private void Record(DbCommand command)
        {
            if (command.Connection is null)
                return;
            lock (_connections) _connections.Add(command.Connection);
        }
    }

    private sealed class ObservingScopeFactory(IServiceScopeFactory inner) : IServiceScopeFactory
    {
        private int _disposedCount;

        public int DisposedCount => Volatile.Read(ref _disposedCount);

        public IServiceScope CreateScope() => new ObservingScope(inner.CreateScope(), this);

        private void OnDisposed() => Interlocked.Increment(ref _disposedCount);

        private sealed class ObservingScope(IServiceScope inner, ObservingScopeFactory owner) : IServiceScope
        {
            public IServiceProvider ServiceProvider => inner.ServiceProvider;

            public void Dispose()
            {
                inner.Dispose();
                owner.OnDisposed();
            }
        }
    }
}
