using System.Data.Common;
using hotjob.Data;
using hotjob.Models;
using hotjob.Models.Admin;
using hotjob.Models.Users;
using hotjob.Services.Admin;
using hotjob.Services.Common;
using hotjob.Services.Notifications;
using hotjob.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using EmployerCompanyService = hotjob.Services.Employer.CompanyService;
using EmployerAdminService = hotjob.Services.Admin.EmployerAdminService;

namespace hotjob.Tests.NotificationTests;

/// <summary>
/// Owner and admin membership decisions notify the affected user atomically with
/// the guarded status write, audit entry and deactivation fields, then push after commit.
/// </summary>
public sealed class MembershipNotificationTests
{
    private static readonly DateTimeOffset Clock = new(2026, 11, 29, 10, 0, 0, TimeSpan.Zero);
    private const string PrivateReason = "Confidential membership finding XYZ-42";

    private static string NamedConnection() =>
        $"Data Source=membership-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";

    private static EmployerCompanyService OwnerService(
        TestFixture fx,
        TimeProvider clock,
        RecordingBroadcaster push,
        ILogger<EmployerCompanyService>? logger = null) =>
        new(fx.Db, logger ?? NullLogger<EmployerCompanyService>.Instance, clock, push);

    private static EmployerAdminService AdminService(
        TestFixture fx,
        TimeProvider clock,
        RecordingBroadcaster push,
        ILogger<EmployerAdminService>? logger = null) =>
        new(fx.Db, fx.CreateAuditService(), logger ?? NullLogger<EmployerAdminService>.Instance, clock, push);

    private static async Task<string> SignInAdminAsync(TestFixture fx)
    {
        var admin = await fx.SeedUserAsync($"admin-{Guid.NewGuid():N}@example.com", role: AppRoles.Admin);
        fx.SignInAdminOnCircuit(admin.Id, admin.Email!);
        return admin.Id;
    }

    private static async Task<(int CompanyId, string OwnerId, int OwnerRowId, int MemberId, string MemberUserId)>
        SeedTeamAsync(
            TestFixture fx,
            MembershipStatus memberStatus = MembershipStatus.Pending,
            bool memberEmployerActive = true,
            bool memberUserActive = true)
    {
        var owner = await fx.SeedUserAsync($"owner-{Guid.NewGuid():N}@example.com", role: AppRoles.Employer);
        var company = new CompanyProfile
        {
            CompanyName = "Membership Co",
            Status = CompanyStatus.Approved,
            IsActive = true
        };
        fx.Db.CompanyProfiles.Add(company);
        await fx.Db.SaveChangesAsync();

        var ownerRow = new Employer
        {
            UserId = owner.Id,
            CompanyProfileId = company.Id,
            FullName = "Owner",
            IsOwner = true,
            MembershipStatus = MembershipStatus.Active,
            IsActive = true
        };
        fx.Db.Employers.Add(ownerRow);

        var memberUser = await fx.SeedUserAsync($"member-{Guid.NewGuid():N}@example.com", role: AppRoles.Employer);
        if (!memberUserActive)
        {
            memberUser.IsActive = false;
            await fx.UserManager.UpdateAsync(memberUser);
        }

        var member = new Employer
        {
            UserId = memberUser.Id,
            CompanyProfileId = company.Id,
            FullName = "Member",
            MembershipStatus = memberStatus,
            IsActive = memberEmployerActive
        };
        fx.Db.Employers.Add(member);
        await fx.Db.SaveChangesAsync();

        return (company.Id, owner.Id, ownerRow.Id, member.Id, memberUser.Id);
    }

    private static void Detach(TestFixture fx)
    {
        foreach (var entry in fx.Db.ChangeTracker.Entries().ToArray())
            entry.State = EntityState.Detached;
    }

    [Theory]
    [InlineData("owner", "approve")]
    [InlineData("owner", "reject")]
    [InlineData("admin", "approve")]
    [InlineData("admin", "reject")]
    public async Task OwnerAndAdminDecisions_NotifyTheAffectedUser(string path, string decision)
    {
        await using var fx = await TestFixture.CreateAsync(sqliteConnectionString: NamedConnection());
        var team = await SeedTeamAsync(fx);
        var adminId = path == "admin" ? await SignInAdminAsync(fx) : null;
        Detach(fx);
        var push = new RecordingBroadcaster();
        var clock = new FakeTimeProvider(Clock);

        ServiceResult result;
        if (path == "owner")
        {
            var service = OwnerService(fx, clock, push);
            result = decision == "approve"
                ? await service.ApproveMemberAsync(team.OwnerId, team.MemberId)
                : await service.RejectMemberAsync(team.OwnerId, team.MemberId);
        }
        else
        {
            var service = AdminService(fx, clock, push);
            result = decision == "approve"
                ? await service.ApproveAsync(team.MemberId, adminId!)
                : await service.RejectAsync(team.MemberId, adminId!, PrivateReason);
        }

        Assert.True(result.Success, string.Join("; ", result.Errors));
        var note = Assert.Single(fx.Db.Notifications.AsNoTracking());
        Assert.Equal(team.MemberUserId, note.UserId);
        Assert.Equal(
            decision == "approve" ? NotificationKinds.MembershipApproved : NotificationKinds.MembershipRejected,
            note.Kind);
        Assert.Contains("Membership Co", note.Title);
        Assert.Contains("Membership Co", note.Content);
        Assert.InRange(note.Title.Length, 1, 200);
        Assert.InRange(note.Content!.Length, 1, 2000);
        Assert.Equal(Clock.UtcDateTime, note.CreatedAt);
        Assert.Null(note.RelatedJobPostingId);
        Assert.False(note.IsRead);
        Assert.Equal(new[] { team.MemberUserId }, push.UserIds);
        if (path == "admin" && decision == "reject")
            Assert.Contains(PrivateReason, note.Content);
        else
            Assert.DoesNotContain(PrivateReason, note.Content);

        var stored = await fx.Db.Employers.AsNoTracking().SingleAsync(e => e.Id == team.MemberId);
        Assert.Equal(
            decision == "approve" ? MembershipStatus.Active : MembershipStatus.Rejected,
            stored.MembershipStatus);
        if (path == "owner")
        {
            Assert.True(stored.IsActive);
            Assert.Null(stored.DeactivationReason);
            Assert.Null(stored.DeactivatedAt);
            Assert.Null(stored.DeactivatedByAdminId);
        }
        else if (decision == "reject")
        {
            Assert.False(stored.IsActive);
            Assert.Equal(PrivateReason, stored.DeactivationReason);
            Assert.Equal(adminId, stored.DeactivatedByAdminId);
            Assert.Equal(Clock.UtcDateTime, stored.DeactivatedAt);
        }
    }

    [Fact]
    public async Task AdminRejectedMember_CanStillReadRejection()
    {
        await using var fx = await TestFixture.CreateAsync(sqliteConnectionString: NamedConnection());
        var team = await SeedTeamAsync(fx);
        var adminId = await SignInAdminAsync(fx);
        Detach(fx);
        var push = new RecordingBroadcaster();

        var result = await AdminService(fx, new FakeTimeProvider(Clock), push)
            .RejectAsync(team.MemberId, adminId, PrivateReason);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        var employer = await fx.Db.Employers.AsNoTracking().SingleAsync(e => e.Id == team.MemberId);
        Assert.Equal(MembershipStatus.Rejected, employer.MembershipStatus);
        Assert.False(employer.IsActive);
        Assert.Equal(PrivateReason, employer.DeactivationReason);
        Assert.True(await fx.Db.Users.AsNoTracking()
            .Where(u => u.Id == team.MemberUserId).Select(u => u.IsActive).SingleAsync());

        var inbox = new NotificationInboxService(
            fx.Services.GetRequiredService<IServiceScopeFactory>(), new RecordingBroadcaster());
        var page = await inbox.ListAsync(team.MemberUserId, 1, 10);
        Assert.True(page.Success, string.Join("; ", page.Errors));
        var item = Assert.Single(page.Data!.Items);
        Assert.Equal(NotificationKinds.MembershipRejected, item.Kind);
        Assert.Contains(PrivateReason, item.Content);
    }

    [Theory]
    [InlineData("foreign", "approve", ServiceErrorType.NotFound)]
    [InlineData("foreign", "reject", ServiceErrorType.NotFound)]
    [InlineData("self", "approve", ServiceErrorType.Conflict)]
    [InlineData("self", "reject", ServiceErrorType.Conflict)]
    [InlineData("owner-member", "approve", ServiceErrorType.Conflict)]
    [InlineData("owner-member", "reject", ServiceErrorType.Conflict)]
    [InlineData("non-owner", "approve", ServiceErrorType.Unauthorized)]
    [InlineData("non-owner", "reject", ServiceErrorType.Unauthorized)]
    public async Task OwnerCannotDecideForeignSelfOrOwnerMember(
        string category,
        string decision,
        ServiceErrorType expected)
    {
        await using var fx = await TestFixture.CreateAsync(sqliteConnectionString: NamedConnection());
        var team = await SeedTeamAsync(fx);
        var foreignUser = await fx.SeedUserAsync($"foreign-{Guid.NewGuid():N}@example.com", role: AppRoles.Employer);
        var otherCompany = new CompanyProfile { CompanyName = "Other Co", Status = CompanyStatus.Approved };
        fx.Db.CompanyProfiles.Add(otherCompany);
        await fx.Db.SaveChangesAsync();
        var foreign = new Employer
        {
            UserId = foreignUser.Id,
            CompanyProfileId = otherCompany.Id,
            FullName = "Foreign",
            MembershipStatus = MembershipStatus.Pending
        };
        var secondOwnerUser = await fx.SeedUserAsync($"second-owner-{Guid.NewGuid():N}@example.com", role: AppRoles.Employer);
        var secondOwner = new Employer
        {
            UserId = secondOwnerUser.Id,
            CompanyProfileId = team.CompanyId,
            FullName = "Second owner",
            IsOwner = true,
            MembershipStatus = MembershipStatus.Active
        };
        fx.Db.Employers.AddRange(foreign, secondOwner);
        await fx.Db.SaveChangesAsync();
        var before = await fx.Db.Employers.AsNoTracking()
            .ToDictionaryAsync(e => e.Id, e => e.MembershipStatus);
        Detach(fx);
        var push = new RecordingBroadcaster();

        var caller = category == "non-owner" ? team.MemberUserId : team.OwnerId;
        var target = category switch
        {
            "foreign" => foreign.Id,
            "self" => team.OwnerRowId,
            "owner-member" => secondOwner.Id,
            _ => team.MemberId
        };
        var service = OwnerService(fx, new FakeTimeProvider(Clock), push);
        var result = decision == "approve"
            ? await service.ApproveMemberAsync(caller, target)
            : await service.RejectMemberAsync(caller, target);

        Assert.Equal(expected, result.ErrorType);
        Assert.Equal(before, await fx.Db.Employers.AsNoTracking()
            .ToDictionaryAsync(e => e.Id, e => e.MembershipStatus));
        Assert.Empty(fx.Db.Notifications.AsNoTracking());
        Assert.Empty(fx.Db.AdminAuditLogs.AsNoTracking());
        Assert.Empty(push.UserIds);
    }

    [Theory]
    [InlineData("owner-wins")]
    [InlineData("admin-wins")]
    public async Task ConcurrentOwnerAdminDecision_HasOneWinner(string scenario)
    {
        var adminWins = scenario == "admin-wins";
        var connectionString = NamedConnection();
        await using var seedFx = await TestFixture.CreateAsync(sqliteConnectionString: connectionString);
        var team = await SeedTeamAsync(seedFx);
        Detach(seedFx);
        var clock = new FakeTimeProvider(Clock);

        await using var winnerFx = await TestFixture.CreateAsync(sqliteConnectionString: connectionString);
        var winnerAdminId = adminWins ? await SignInAdminAsync(winnerFx) : null;
        var winnerPush = new RecordingBroadcaster();
        var winnerSucceeded = false;
        Func<Task> winnerCall = async () =>
        {
            if (adminWins)
                winnerSucceeded = (await AdminService(winnerFx, clock, winnerPush)
                    .ApproveAsync(team.MemberId, winnerAdminId!)).Success;
            else
                winnerSucceeded = (await OwnerService(winnerFx, clock, winnerPush)
                    .ApproveMemberAsync(team.OwnerId, team.MemberId)).Success;
        };

        var race = new RunOnceOnTransactionStartInterceptor(winnerCall);
        await using var loserFx = await TestFixture.CreateAsync(
            services => services.AddDbContext<ApplicationDbContext>(options => options.AddInterceptors(race)),
            connectionString);
        var loserAdminId = adminWins ? null : await SignInAdminAsync(loserFx);
        var loserPush = new RecordingBroadcaster();
        race.Arm();

        ServiceResult loser;
        if (adminWins)
            loser = await OwnerService(loserFx, clock, loserPush)
                .ApproveMemberAsync(team.OwnerId, team.MemberId);
        else
            loser = await AdminService(loserFx, clock, loserPush)
                .ApproveAsync(team.MemberId, loserAdminId!);

        Assert.True(winnerSucceeded);
        Assert.Equal(1, race.Runs);
        Assert.Equal(ServiceErrorType.Conflict, loser.ErrorType);
        var stored = await loserFx.Db.Employers.AsNoTracking().SingleAsync(e => e.Id == team.MemberId);
        Assert.Equal(MembershipStatus.Active, stored.MembershipStatus);
        var note = Assert.Single(loserFx.Db.Notifications.AsNoTracking());
        Assert.Equal(NotificationKinds.MembershipApproved, note.Kind);
        Assert.Equal(team.MemberUserId, note.UserId);
        Assert.Equal(new[] { team.MemberUserId }, winnerPush.UserIds);
        Assert.Empty(loserPush.UserIds);
        var audits = await loserFx.Db.AdminAuditLogs.AsNoTracking().ToListAsync();
        if (adminWins)
            Assert.Equal(AuditActions.EmployerApprove, Assert.Single(audits).Action);
        else
            Assert.Empty(audits);

        // Same context, no manual detach: the retry reads the winner's state.
        ServiceResult retry;
        if (adminWins)
            retry = await OwnerService(loserFx, clock, loserPush)
                .ApproveMemberAsync(team.OwnerId, team.MemberId);
        else
            retry = await AdminService(loserFx, clock, loserPush)
                .ApproveAsync(team.MemberId, loserAdminId!);
        Assert.Equal(ServiceErrorType.Conflict, retry.ErrorType);
        Assert.Single(loserFx.Db.Notifications.AsNoTracking());
        Assert.Empty(loserPush.UserIds);
    }

    [Fact]
    public async Task AuditFailure_RollsBackMemberAndNotification()
    {
        await using var fx = await TestFixture.CreateAsync(sqliteConnectionString: NamedConnection());
        var team = await SeedTeamAsync(fx);
        var adminId = await SignInAdminAsync(fx);
        Detach(fx);
        await fx.Db.Database.ExecuteSqlRawAsync(
            "CREATE TRIGGER fail_audit BEFORE INSERT ON AdminAuditLogs BEGIN SELECT RAISE(ABORT, 'audit unavailable'); END");
        var push = new RecordingBroadcaster();
        var clock = new FakeTimeProvider(Clock);

        await Assert.ThrowsAsync<DbUpdateException>(() =>
            AdminService(fx, clock, push).RejectAsync(team.MemberId, adminId, PrivateReason));

        Assert.Empty(push.UserIds);
        var employer = await fx.Db.Employers.AsNoTracking().SingleAsync(e => e.Id == team.MemberId);
        Assert.Equal(MembershipStatus.Pending, employer.MembershipStatus);
        Assert.True(employer.IsActive);
        Assert.Null(employer.DeactivatedAt);
        Assert.Null(employer.DeactivatedByAdminId);
        Assert.Null(employer.DeactivationReason);
        Assert.Empty(fx.Db.Notifications.AsNoTracking());
        Assert.Empty(fx.Db.AdminAuditLogs.AsNoTracking());
        Assert.Empty(fx.Db.ChangeTracker.Entries());

        await fx.Db.Database.ExecuteSqlRawAsync("DROP TRIGGER fail_audit");
        var retry = await AdminService(fx, clock, push).RejectAsync(team.MemberId, adminId, PrivateReason);
        Assert.True(retry.Success, string.Join("; ", retry.Errors));
        Assert.Single(fx.Db.Notifications.AsNoTracking());
        Assert.Single(fx.Db.AdminAuditLogs.AsNoTracking());
        Assert.Equal(new[] { team.MemberUserId }, push.UserIds);
    }

    [Fact]
    public async Task OwnerFailure_CleansUpItsNotification_AndKeepsUnrelatedTracking()
    {
        await using var fx = await TestFixture.CreateAsync(sqliteConnectionString: NamedConnection());
        var team = await SeedTeamAsync(fx);
        var unrelated = new CompanyProfile { CompanyName = "Unrelated", Status = CompanyStatus.Approved };
        fx.Db.CompanyProfiles.Add(unrelated);
        await fx.Db.SaveChangesAsync();
        var trackedUnrelated = await fx.Db.CompanyProfiles.SingleAsync(c => c.Id == unrelated.Id);
        trackedUnrelated.Website = "https://kept.example";
        Assert.Equal(EntityState.Modified, fx.Db.Entry(trackedUnrelated).State);
        await fx.Db.Database.ExecuteSqlRawAsync(
            "CREATE TRIGGER fail_note BEFORE INSERT ON Notifications BEGIN SELECT RAISE(ABORT, 'note unavailable'); END");
        var push = new RecordingBroadcaster();

        await Assert.ThrowsAsync<DbUpdateException>(() => OwnerService(fx, new FakeTimeProvider(Clock), push)
            .ApproveMemberAsync(team.OwnerId, team.MemberId));

        Assert.Empty(push.UserIds);
        Assert.Equal(MembershipStatus.Pending,
            (await fx.Db.Employers.AsNoTracking().SingleAsync(e => e.Id == team.MemberId)).MembershipStatus);
        Assert.Empty(fx.Db.Notifications.AsNoTracking());
        Assert.Empty(fx.Db.ChangeTracker.Entries<Notification>());
        Assert.Equal(EntityState.Modified, fx.Db.Entry(trackedUnrelated).State);

        await fx.Db.Database.ExecuteSqlRawAsync("DROP TRIGGER fail_note");
        await fx.Db.SaveChangesAsync();
        Assert.Equal("https://kept.example",
            (await fx.Db.CompanyProfiles.AsNoTracking().SingleAsync(c => c.Id == unrelated.Id)).Website);
        Assert.Empty(fx.Db.Notifications.AsNoTracking());
    }

    [Fact]
    public async Task MembershipReason_IsAbsentFromOrdinaryLogs()
    {
        await using var fx = await TestFixture.CreateAsync(sqliteConnectionString: NamedConnection());
        var team = await SeedTeamAsync(fx);
        var adminId = await SignInAdminAsync(fx);
        Detach(fx);
        var logs = new CapturingLogger<EmployerAdminService>();

        var result = await AdminService(fx, new FakeTimeProvider(Clock), new RecordingBroadcaster(), logs)
            .RejectAsync(team.MemberId, adminId, PrivateReason);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.DoesNotContain(PrivateReason, string.Join("\n", logs.Messages));
        var note = Assert.Single(fx.Db.Notifications.AsNoTracking());
        Assert.Contains(PrivateReason, note.Content);
        var audit = Assert.Single(fx.Db.AdminAuditLogs.AsNoTracking());
        Assert.Contains(PrivateReason, audit.Detail);
        Assert.Equal(team.MemberUserId, note.UserId);
    }

    [Theory]
    [InlineData("owner", "approve")]
    [InlineData("owner", "reject")]
    [InlineData("admin", "approve")]
    [InlineData("admin", "reject")]
    public async Task DisabledRecipient_ReceivesNoNotification_ButDecisionPersists(string path, string decision)
    {
        await using var fx = await TestFixture.CreateAsync(sqliteConnectionString: NamedConnection());
        var team = await SeedTeamAsync(fx, memberUserActive: false);
        var adminId = path == "admin" ? await SignInAdminAsync(fx) : null;
        Detach(fx);
        var push = new RecordingBroadcaster();

        ServiceResult result;
        if (path == "owner")
        {
            var service = OwnerService(fx, new FakeTimeProvider(Clock), push);
            result = decision == "approve"
                ? await service.ApproveMemberAsync(team.OwnerId, team.MemberId)
                : await service.RejectMemberAsync(team.OwnerId, team.MemberId);
        }
        else
        {
            var service = AdminService(fx, new FakeTimeProvider(Clock), push);
            result = decision == "approve"
                ? await service.ApproveAsync(team.MemberId, adminId!)
                : await service.RejectAsync(team.MemberId, adminId!, PrivateReason);
        }

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal(
            decision == "approve" ? MembershipStatus.Active : MembershipStatus.Rejected,
            (await fx.Db.Employers.AsNoTracking().SingleAsync(e => e.Id == team.MemberId)).MembershipStatus);
        if (path == "admin")
        {
            // EmployerAdmin stages unconditionally (appears on unlock); push stays gated.
            var staged = Assert.Single(fx.Db.Notifications.AsNoTracking());
            Assert.Equal(team.MemberUserId, staged.UserId);
        }
        else
        {
            Assert.Empty(fx.Db.Notifications.AsNoTracking());
        }
        Assert.Empty(push.UserIds);
        if (path == "admin")
            Assert.Single(fx.Db.AdminAuditLogs.AsNoTracking());
        else
            Assert.Empty(fx.Db.AdminAuditLogs.AsNoTracking());
    }

    [Theory]
    [InlineData("owner")]
    [InlineData("admin")]
    public async Task InactiveEmployerTarget_RejectStillNotifiesActiveUser(string path)
    {
        await using var fx = await TestFixture.CreateAsync(sqliteConnectionString: NamedConnection());
        var team = await SeedTeamAsync(fx, memberEmployerActive: false);
        var adminId = path == "admin" ? await SignInAdminAsync(fx) : null;
        Detach(fx);
        var push = new RecordingBroadcaster();

        // A deactivated employer cannot be approved (it must be reactivated first), but a
        // rejection decision still notifies the active user who owns the account.
        ServiceResult result;
        if (path == "owner")
            result = await OwnerService(fx, new FakeTimeProvider(Clock), push)
                .RejectMemberAsync(team.OwnerId, team.MemberId);
        else
            result = await AdminService(fx, new FakeTimeProvider(Clock), push)
                .RejectAsync(team.MemberId, adminId!, PrivateReason);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        var note = Assert.Single(fx.Db.Notifications.AsNoTracking());
        Assert.Equal(team.MemberUserId, note.UserId);
        Assert.Equal(new[] { team.MemberUserId }, push.UserIds);
        Assert.False((await fx.Db.Employers.AsNoTracking().SingleAsync(e => e.Id == team.MemberId)).IsActive);
    }

    [Theory]
    [InlineData("owner")]
    [InlineData("admin")]
    public async Task PretrackedStaleTarget_CannotOverwriteGuardedDecision(string path)
    {
        await using var fx = await TestFixture.CreateAsync(sqliteConnectionString: NamedConnection());
        var team = await SeedTeamAsync(fx);
        var adminId = path == "admin" ? await SignInAdminAsync(fx) : null;
        var preTracked = await fx.Db.Employers.SingleAsync(e => e.Id == team.MemberId);
        preTracked.MembershipStatus = MembershipStatus.Active;
        preTracked.IsActive = false;
        Assert.Equal(EntityState.Modified, fx.Db.Entry(preTracked).State);
        var push = new RecordingBroadcaster();

        ServiceResult result;
        if (path == "owner")
            result = await OwnerService(fx, new FakeTimeProvider(Clock), push)
                .ApproveMemberAsync(team.OwnerId, team.MemberId);
        else
            result = await AdminService(fx, new FakeTimeProvider(Clock), push)
                .RejectAsync(team.MemberId, adminId!, PrivateReason);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        var stored = await fx.Db.Employers.AsNoTracking().SingleAsync(e => e.Id == team.MemberId);
        if (path == "owner")
        {
            Assert.Equal(MembershipStatus.Active, stored.MembershipStatus);
            Assert.True(stored.IsActive);
        }
        else
        {
            Assert.Equal(MembershipStatus.Rejected, stored.MembershipStatus);
            Assert.False(stored.IsActive);
            Assert.Equal(PrivateReason, stored.DeactivationReason);
        }

        Assert.Single(fx.Db.Notifications.AsNoTracking());
        Assert.Equal(new[] { team.MemberUserId }, push.UserIds);
        if (path == "admin")
            Assert.Single(fx.Db.AdminAuditLogs.AsNoTracking());
    }

    /// <summary>
    /// Fires the competing decision once, on a separate connection over the same
    /// named shared-cache database, between the loser's snapshot and its guarded write.
    /// </summary>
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

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception));
    }
}
