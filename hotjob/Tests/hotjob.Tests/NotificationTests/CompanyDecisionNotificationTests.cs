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

namespace hotjob.Tests.NotificationTests;

/// <summary>
/// Company moderation decisions notify eligible owners and active members in the
/// same transaction as the status write and audit entry, then push after commit.
/// </summary>
public sealed class CompanyDecisionNotificationTests
{
    private static readonly DateTimeOffset Clock = new(2026, 11, 29, 9, 0, 0, TimeSpan.Zero);

    private static string NamedConnection() =>
        $"Data Source=company-decision-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";

    private static CompanyAdminService Service(
        TestFixture fx,
        TimeProvider clock,
        INotificationBroadcaster? push = null,
        ILogger<CompanyAdminService>? logger = null) =>
        new(fx.Db, fx.CreateAuditService(), logger ?? NullLogger<CompanyAdminService>.Instance, clock, push);

    private static async Task<string> SignInAsync(TestFixture fx)
    {
        var admin = await fx.SeedUserAsync($"admin-{Guid.NewGuid():N}@example.com", role: AppRoles.Admin);
        fx.SignInAdminOnCircuit(admin.Id, admin.Email!);
        return admin.Id;
    }

    private static async Task<CompanyProfile> SeedCompanyAsync(
        TestFixture fx,
        string name = "Decision Co",
        CompanyStatus status = CompanyStatus.Pending,
        bool isActive = true)
    {
        var company = new CompanyProfile { CompanyName = name, Status = status, IsActive = isActive };
        fx.Db.CompanyProfiles.Add(company);
        await fx.Db.SaveChangesAsync();
        return company;
    }

    private static async Task<string> SeedMemberAsync(
        TestFixture fx,
        int companyId,
        string label,
        bool isOwner = false,
        MembershipStatus membership = MembershipStatus.Active,
        bool employerActive = true,
        bool userActive = true)
    {
        var user = await fx.SeedUserAsync($"{label}-{Guid.NewGuid():N}@example.com", role: AppRoles.Employer);
        if (!userActive)
        {
            user.IsActive = false;
            await fx.UserManager.UpdateAsync(user);
        }

        fx.Db.Employers.Add(new Employer
        {
            UserId = user.Id,
            CompanyProfileId = companyId,
            FullName = label,
            IsOwner = isOwner,
            MembershipStatus = membership,
            IsActive = employerActive
        });
        await fx.Db.SaveChangesAsync();
        return user.Id;
    }

    private static void Detach(TestFixture fx)
    {
        foreach (var entry in fx.Db.ChangeTracker.Entries().ToArray())
            entry.State = EntityState.Detached;
    }

    [Fact]
    public async Task Decisions_NotifyOnlyOwnerAndActiveMembers()
    {
        await using var fx = await TestFixture.CreateAsync(sqliteConnectionString: NamedConnection());
        var admin = await SignInAsync(fx);
        var company = await SeedCompanyAsync(fx);
        var owner = await SeedMemberAsync(fx, company.Id, "owner", isOwner: true, membership: MembershipStatus.Pending);
        var member = await SeedMemberAsync(fx, company.Id, "member");
        await SeedMemberAsync(fx, company.Id, "pending", membership: MembershipStatus.Pending);
        await SeedMemberAsync(fx, company.Id, "rejected", membership: MembershipStatus.Rejected);
        await SeedMemberAsync(fx, company.Id, "inactive-employer", employerActive: false);
        await SeedMemberAsync(fx, company.Id, "disabled-user", userActive: false);
        var other = await SeedCompanyAsync(fx, name: "Other Co");
        var otherOwner = await SeedMemberAsync(fx, other.Id, "other-owner", isOwner: true);
        Detach(fx);

        var push = new RecordingBroadcaster();
        var service = Service(fx, new FakeTimeProvider(Clock), push);
        Assert.True((await service.ApproveAsync(company.Id, admin)).Success);
        Assert.True((await service.RejectAsync(company.Id, admin, "  Licence missing  ")).Success);
        Assert.True((await service.DeactivateAsync(company.Id, admin, "Complaint")).Success);
        Assert.True((await service.ReactivateAsync(company.Id, admin)).Success);

        var expected = new[] { owner, member };
        var notes = await fx.Db.Notifications.AsNoTracking().OrderBy(note => note.Id).ToListAsync();
        Assert.Equal(8, notes.Count);
        var kinds = new[]
        {
            NotificationKinds.CompanyApproved,
            NotificationKinds.CompanyRejected,
            NotificationKinds.CompanySuspended,
            NotificationKinds.CompanyReactivated
        };
        foreach (var kind in kinds)
        {
            var batch = notes.Where(note => note.Kind == kind).ToList();
            Assert.Equal(2, batch.Count);
            Assert.Equal(expected.Order(), batch.Select(note => note.UserId).Order());
            Assert.All(batch, note =>
            {
                Assert.Contains("Decision Co", note.Content);
                Assert.Equal(Clock.UtcDateTime, note.CreatedAt);
                Assert.Null(note.RelatedJobPostingId);
                Assert.InRange(note.Title.Length, 1, 200);
                Assert.InRange(note.Content!.Length, 1, 2000);
                Assert.False(note.IsRead);
            });
        }

        Assert.All(notes.Where(note => note.Kind == NotificationKinds.CompanyRejected),
            note => Assert.Contains("Licence missing", note.Content));
        Assert.All(notes.Where(note => note.Kind == NotificationKinds.CompanySuspended),
            note => Assert.Contains("Complaint", note.Content));
        Assert.DoesNotContain(notes, note => note.UserId == otherOwner);
        Assert.Equal(8, push.UserIds.Count);
        Assert.All(push.UserIds, userId => Assert.Contains(userId, expected));
        Assert.All(notes, note => Assert.Null(note.RelatedJobPostingId));
    }

    [Fact]
    public async Task Suspension_RejectionDoNotFilterOutTheirOwnAudience()
    {
        await using var fx = await TestFixture.CreateAsync(sqliteConnectionString: NamedConnection());
        var admin = await SignInAsync(fx);
        var company = await SeedCompanyAsync(fx, status: CompanyStatus.Approved);
        var owner = await SeedMemberAsync(fx, company.Id, "owner", isOwner: true);
        Detach(fx);
        var push = new RecordingBroadcaster();
        var service = Service(fx, new FakeTimeProvider(Clock), push);

        Assert.True((await service.DeactivateAsync(company.Id, admin)).Success);
        Assert.False((await fx.Db.CompanyProfiles.AsNoTracking().SingleAsync(c => c.Id == company.Id)).IsActive);
        Assert.True((await service.RejectAsync(company.Id, admin, "Fraud")).Success);

        var notes = await fx.Db.Notifications.AsNoTracking().OrderBy(note => note.Id).ToListAsync();
        Assert.Equal(2, notes.Count);
        Assert.Equal(NotificationKinds.CompanySuspended, notes[0].Kind);
        Assert.Equal(NotificationKinds.CompanyRejected, notes[1].Kind);
        Assert.All(notes, note =>
        {
            Assert.Equal(owner, note.UserId);
            Assert.Contains("Decision Co", note.Content);
        });
        Assert.Contains("Fraud", notes[1].Content);
        Assert.Equal(new[] { owner, owner }, push.UserIds);
    }

    [Fact]
    public async Task ReactivateRejectedCompany_DoesNotClaimApproval()
    {
        await using var fx = await TestFixture.CreateAsync(sqliteConnectionString: NamedConnection());
        var admin = await SignInAsync(fx);
        var company = await SeedCompanyAsync(fx, status: CompanyStatus.Rejected, isActive: false);
        var owner = await SeedMemberAsync(fx, company.Id, "owner", isOwner: true);
        Detach(fx);
        var push = new RecordingBroadcaster();

        var result = await Service(fx, new FakeTimeProvider(Clock), push).ReactivateAsync(company.Id, admin);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        var stored = await fx.Db.CompanyProfiles.AsNoTracking().SingleAsync(c => c.Id == company.Id);
        Assert.Equal(CompanyStatus.Rejected, stored.Status);
        Assert.True(stored.IsActive);
        var note = Assert.Single(fx.Db.Notifications.AsNoTracking());
        Assert.Equal(owner, note.UserId);
        Assert.Equal(NotificationKinds.CompanyReactivated, note.Kind);
        Assert.Contains("Decision Co", note.Content);
        Assert.DoesNotContain("approv", note.Content, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(new[] { owner }, push.UserIds);
        Assert.Equal(AuditActions.CompanyReactivate,
            Assert.Single(fx.Db.AdminAuditLogs.AsNoTracking()).Action);
    }

    [Fact]
    public async Task SameStateAndStaleExpectedState_DoNotNotify()
    {
        await using var fx = await TestFixture.CreateAsync(sqliteConnectionString: NamedConnection());
        var admin = await SignInAsync(fx);
        var approved = await SeedCompanyAsync(fx, name: "Approved Co", status: CompanyStatus.Approved);
        var rejected = await SeedCompanyAsync(fx, name: "Rejected Co", status: CompanyStatus.Rejected);
        var inactive = await SeedCompanyAsync(fx, name: "Inactive Co", status: CompanyStatus.Approved, isActive: false);
        await SeedMemberAsync(fx, approved.Id, "approved-owner", isOwner: true);
        await SeedMemberAsync(fx, rejected.Id, "rejected-owner", isOwner: true);
        await SeedMemberAsync(fx, inactive.Id, "inactive-owner", isOwner: true);
        Detach(fx);
        var push = new RecordingBroadcaster();
        var service = Service(fx, new FakeTimeProvider(Clock), push);

        Assert.Equal(ServiceErrorType.Conflict, (await service.ApproveAsync(approved.Id, admin)).ErrorType);
        Assert.Equal(ServiceErrorType.Conflict, (await service.RejectAsync(rejected.Id, admin, "Late")).ErrorType);
        Assert.Equal(ServiceErrorType.Conflict, (await service.DeactivateAsync(inactive.Id, admin)).ErrorType);
        Assert.Equal(ServiceErrorType.Conflict, (await service.ReactivateAsync(approved.Id, admin)).ErrorType);

        Assert.Empty(fx.Db.Notifications.AsNoTracking());
        Assert.Empty(fx.Db.AdminAuditLogs.AsNoTracking());
        Assert.Empty(push.UserIds);

        var connectionString = NamedConnection();
        await using var raceFx = await TestFixture.CreateAsync(sqliteConnectionString: connectionString);
        var company = await SeedCompanyAsync(raceFx);
        var recipient = await SeedMemberAsync(raceFx, company.Id, "owner", isOwner: true);
        Detach(raceFx);

        var race = new WriteAfterCompanySelectionInterceptor(connectionString)
        {
            CompanyId = company.Id,
            Status = CompanyStatus.Rejected
        };
        await using var racingFx = await TestFixture.CreateAsync(
            services => services.AddDbContext<ApplicationDbContext>(options => options.AddInterceptors(race)),
            connectionString);
        var racingAdmin = await SignInAsync(racingFx);
        var racingPush = new RecordingBroadcaster();
        var racingService = Service(racingFx, new FakeTimeProvider(Clock), racingPush);
        race.Arm();

        var lost = await racingService.ApproveAsync(company.Id, racingAdmin);

        Assert.Equal(ServiceErrorType.Conflict, lost.ErrorType);
        Assert.Equal(1, race.ExternalWrites);
        Assert.Equal(CompanyStatus.Rejected,
            await racingFx.Db.CompanyProfiles.AsNoTracking().Where(c => c.Id == company.Id)
                .Select(c => c.Status).SingleAsync());
        Assert.Empty(racingFx.Db.AdminAuditLogs.AsNoTracking());
        Assert.Empty(racingFx.Db.Notifications.AsNoTracking());
        Assert.Empty(racingPush.UserIds);

        // Same context, no manual detach: the retry must read the winner's state.
        var retry = await racingService.ApproveAsync(company.Id, racingAdmin);

        Assert.True(retry.Success, string.Join("; ", retry.Errors));
        Assert.Equal(CompanyStatus.Approved,
            await racingFx.Db.CompanyProfiles.AsNoTracking().Where(c => c.Id == company.Id)
                .Select(c => c.Status).SingleAsync());
        var note = Assert.Single(racingFx.Db.Notifications.AsNoTracking());
        Assert.Equal(recipient, note.UserId);
        Assert.Equal(NotificationKinds.CompanyApproved, note.Kind);
        Assert.Equal(new[] { recipient }, racingPush.UserIds);
    }

    [Fact]
    public async Task CompetingSuspensionBetweenApprovalSnapshotAndCas_YieldsConflict()
    {
        var setup = await RaceSetupAsync(CompanyStatus.Pending, true, null, false);
        await using var seedFx = setup.SeedFx;
        await using var fx = setup.Fx;

        var result = await setup.Service.ApproveAsync(setup.CompanyId, setup.AdminId);

        Assert.Equal(ServiceErrorType.Conflict, result.ErrorType);
        Assert.Equal(1, setup.Race.ExternalWrites);
        var stored = await fx.Db.CompanyProfiles.AsNoTracking().SingleAsync(c => c.Id == setup.CompanyId);
        Assert.Equal(CompanyStatus.Pending, stored.Status);
        Assert.False(stored.IsActive);
        Assert.Empty(fx.Db.AdminAuditLogs.AsNoTracking());
        Assert.Empty(fx.Db.Notifications.AsNoTracking());
        Assert.Empty(setup.Push.UserIds);
    }

    [Theory]
    [InlineData("reject", CompanyStatus.Pending, true, null, false)]
    [InlineData("deactivate", CompanyStatus.Approved, true, CompanyStatus.Rejected, null)]
    [InlineData("reactivate", CompanyStatus.Approved, false, CompanyStatus.Rejected, null)]
    public async Task OtherDecisions_GuardBothStatusAndActivity(
        string decision,
        CompanyStatus startStatus,
        bool startActive,
        CompanyStatus? racingStatus,
        bool? racingActive)
    {
        var setup = await RaceSetupAsync(startStatus, startActive, racingStatus, racingActive);
        await using var seedFx = setup.SeedFx;
        await using var fx = setup.Fx;

        var result = decision switch
        {
            "reject" => await setup.Service.RejectAsync(setup.CompanyId, setup.AdminId, "Late"),
            "deactivate" => await setup.Service.DeactivateAsync(setup.CompanyId, setup.AdminId),
            "reactivate" => await setup.Service.ReactivateAsync(setup.CompanyId, setup.AdminId),
            _ => throw new InvalidOperationException()
        };

        Assert.Equal(ServiceErrorType.Conflict, result.ErrorType);
        Assert.Equal(1, setup.Race.ExternalWrites);
        var stored = await fx.Db.CompanyProfiles.AsNoTracking().SingleAsync(c => c.Id == setup.CompanyId);
        Assert.Equal(racingStatus ?? startStatus, stored.Status);
        Assert.Equal(racingActive ?? startActive, stored.IsActive);
        Assert.Empty(fx.Db.AdminAuditLogs.AsNoTracking());
        Assert.Empty(fx.Db.Notifications.AsNoTracking());
        Assert.Empty(setup.Push.UserIds);
    }

    [Fact]
    public async Task PretrackedModifiedTarget_CannotOverwriteGuardedApproval()
    {
        await using var fx = await TestFixture.CreateAsync(sqliteConnectionString: NamedConnection());
        var admin = await SignInAsync(fx);
        var company = await SeedCompanyAsync(fx);
        var recipient = await SeedMemberAsync(fx, company.Id, "owner", isOwner: true);
        var preTracked = Assert.Single(await fx.Db.CompanyProfiles
            .Where(c => c.Id == company.Id)
            .ToListAsync());
        preTracked.Status = CompanyStatus.Rejected;
        Assert.Equal(EntityState.Modified, fx.Db.Entry(preTracked).State);

        var push = new RecordingBroadcaster();
        var service = Service(fx, new FakeTimeProvider(Clock), push);

        var approved = await service.ApproveAsync(company.Id, admin);

        Assert.True(approved.Success, string.Join("; ", approved.Errors));
        var stored = await fx.Db.CompanyProfiles.AsNoTracking().SingleAsync(c => c.Id == company.Id);
        Assert.Equal(CompanyStatus.Approved, stored.Status);
        Assert.True(stored.IsActive);
        Assert.Equal(CompanyStatus.Approved, preTracked.Status);
        var note = Assert.Single(fx.Db.Notifications.AsNoTracking());
        Assert.Equal(NotificationKinds.CompanyApproved, note.Kind);
        Assert.Equal(recipient, note.UserId);
        Assert.Equal(AuditActions.CompanyApprove,
            Assert.Single(fx.Db.AdminAuditLogs.AsNoTracking()).Action);
        Assert.Equal(new[] { recipient }, push.UserIds);

        // Same context, no test-side detach: the follow-up must read the committed state.
        var followUp = await service.DeactivateAsync(company.Id, admin);

        Assert.True(followUp.Success, string.Join("; ", followUp.Errors));
        Assert.False((await fx.Db.CompanyProfiles.AsNoTracking().SingleAsync(c => c.Id == company.Id)).IsActive);
        Assert.Equal(2, await fx.Db.Notifications.AsNoTracking().CountAsync());
        Assert.Equal(new[] { recipient, recipient }, push.UserIds);
    }

    [Fact]
    public async Task AuditFailure_RollsBackCompanyAndMessages()
    {
        var connectionString = NamedConnection();
        await using var fx = await TestFixture.CreateAsync(sqliteConnectionString: connectionString);
        var admin = await SignInAsync(fx);
        var company = await SeedCompanyAsync(fx);
        await SeedMemberAsync(fx, company.Id, "owner", isOwner: true);
        Detach(fx);
        await fx.Db.Database.ExecuteSqlRawAsync(
            "CREATE TRIGGER fail_audit BEFORE INSERT ON AdminAuditLogs BEGIN SELECT RAISE(ABORT, 'audit unavailable'); END");
        var push = new RecordingBroadcaster();

        await Assert.ThrowsAsync<DbUpdateException>(() =>
            Service(fx, new FakeTimeProvider(Clock), push).ApproveAsync(company.Id, admin));

        Assert.Empty(push.UserIds);
        Assert.Equal(CompanyStatus.Pending,
            await fx.Db.CompanyProfiles.AsNoTracking().Where(c => c.Id == company.Id)
                .Select(c => c.Status).SingleAsync());
        Assert.Empty(fx.Db.Notifications.AsNoTracking());
        Assert.Empty(fx.Db.AdminAuditLogs.AsNoTracking());
        Assert.Empty(fx.Db.ChangeTracker.Entries());

        await fx.Db.Database.ExecuteSqlRawAsync("DROP TRIGGER fail_audit");
        Assert.True((await Service(fx, new FakeTimeProvider(Clock), push).ApproveAsync(company.Id, admin)).Success);
        Assert.Single(fx.Db.Notifications.AsNoTracking());
        Assert.Single(push.UserIds);
    }

    [Fact]
    public async Task CompanyReason_IsAbsentFromOrdinaryLogs()
    {
        await using var fx = await TestFixture.CreateAsync(sqliteConnectionString: NamedConnection());
        var admin = await SignInAsync(fx);
        var company = await SeedCompanyAsync(fx);
        var owner = await SeedMemberAsync(fx, company.Id, "owner", isOwner: true);
        Detach(fx);
        const string privateReason = "Confidential fraud finding XYZ-42";
        var logs = new CapturingLogger<CompanyAdminService>();

        var result = await Service(fx, new FakeTimeProvider(Clock), new RecordingBroadcaster(), logs)
            .RejectAsync(company.Id, admin, privateReason);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.DoesNotContain(privateReason, string.Join("\n", logs.Messages));
        var note = Assert.Single(fx.Db.Notifications.AsNoTracking());
        Assert.Contains(privateReason, note.Content);
        var audit = Assert.Single(fx.Db.AdminAuditLogs.AsNoTracking());
        Assert.Contains(privateReason, audit.Detail);
        Assert.Equal(owner, note.UserId);
    }

    private static async Task<(
        TestFixture SeedFx,
        TestFixture Fx,
        int CompanyId,
        string AdminId,
        string Recipient,
        WriteAfterCompanySelectionInterceptor Race,
        CompanyAdminService Service,
        RecordingBroadcaster Push)> RaceSetupAsync(
        CompanyStatus status,
        bool isActive,
        CompanyStatus? racingStatus,
        bool? racingIsActive)
    {
        var connectionString = NamedConnection();
        var seedFx = await TestFixture.CreateAsync(sqliteConnectionString: connectionString);
        await SignInAsync(seedFx);
        var company = await SeedCompanyAsync(seedFx, status: status, isActive: isActive);
        var recipient = await SeedMemberAsync(seedFx, company.Id, "owner", isOwner: true);
        Detach(seedFx);

        var race = new WriteAfterCompanySelectionInterceptor(connectionString)
        {
            CompanyId = company.Id,
            Status = racingStatus,
            IsActive = racingIsActive
        };
        var fx = await TestFixture.CreateAsync(
            services => services.AddDbContext<ApplicationDbContext>(options => options.AddInterceptors(race)),
            connectionString);
        var admin = await SignInAsync(fx);
        var push = new RecordingBroadcaster();
        var service = Service(fx, new FakeTimeProvider(Clock), push);
        race.Arm();

        return (seedFx, fx, company.Id, admin, recipient, race, service, push);
    }

    /// <summary>
    /// Fires once as the service opens its write transaction: after snapshot but
    /// before the guarded company write. Uses a separate connection over the
    /// named shared-cache database so the race is deterministic.
    /// </summary>
    private sealed class WriteAfterCompanySelectionInterceptor(string connectionString) : DbTransactionInterceptor
    {
        private int armed;

        public int CompanyId { get; init; }
        public CompanyStatus? Status { get; init; }
        public bool? IsActive { get; init; }
        public int ExternalWrites { get; private set; }

        public void Arm() => Interlocked.Exchange(ref armed, 1);

        public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
            DbConnection connection,
            TransactionStartingEventData eventData,
            InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref armed, 0) == 1)
            {
                await using var db = new ApplicationDbContext(
                    new DbContextOptionsBuilder<ApplicationDbContext>()
                        .UseSqlite(connectionString)
                        .Options);
                var target = db.CompanyProfiles.Where(company => company.Id == CompanyId);
                if (Status.HasValue)
                {
                    ExternalWrites += await target.ExecuteUpdateAsync(
                        setters => setters.SetProperty(company => company.Status, Status.Value),
                        cancellationToken);
                }
                if (IsActive.HasValue)
                {
                    ExternalWrites += await target.ExecuteUpdateAsync(
                        setters => setters.SetProperty(company => company.IsActive, IsActive.Value),
                        cancellationToken);
                }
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
