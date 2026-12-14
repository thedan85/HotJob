// Audit-fix regression tests (cluster admin): each test pins one finding from
// hotjob-audit fixes/admin.json. Behavioural tests use two contexts / interceptors
// on a shared in-memory SQLite database to reproduce the race deterministically.
using System.Data.Common;
using hotjob.Data;
using hotjob.DTOs.Admin;
using hotjob.DTOs.Candidate;
using hotjob.Models;
using hotjob.Models.Admin;
using hotjob.Models.Application;
using hotjob.Models.Billing;
using hotjob.Models.Job;
using hotjob.Models.Resume;
using hotjob.Models.Users;
using hotjob.Services.Admin;
using hotjob.Services.Billing;
using hotjob.Services.Candidate;
using hotjob.Services.Common;
using hotjob.Services.Job;
using hotjob.Tests.Support;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace hotjob.Tests.AdminTests;

public sealed class AdminAuditFixesTests
{
    private const string AdminEmail = "fix-admin@example.com";

    private sealed class StubStorage(string? failUrl = null) : ICvFileStorage
    {
        public List<string> Deleted { get; } = [];

        public Task<ServiceResult<string>> SaveAsync(int candidateId, string? fileName, long length, Stream content, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public bool TryResolvePath(string? relativeUrl, out string fullPath)
        {
            fullPath = string.Empty;
            return false;
        }

        public Task<bool> DeleteAsync(string? relativeUrl, CancellationToken cancellationToken = default)
        {
            if (relativeUrl is not null)
                Deleted.Add(relativeUrl);
            return Task.FromResult(relativeUrl != failUrl);
        }
    }

    private static async Task<string> SignInAdminAsync(TestFixture fx)
    {
        var admin = await fx.SeedUserAsync(AdminEmail, role: AppRoles.Admin);
        fx.SignInAdminOnCircuit(admin.Id, AdminEmail);
        return admin.Id;
    }

    private static ApplicationDbContext SecondCtx(SqliteConnection connection) =>
        new(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);

    private static ApplicationDbContext NamedCtx(string cs, params DbCommandInterceptor[] interceptors) =>
        new(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(cs).AddInterceptors(interceptors).Options);

    private static string NamedCs() => $"Data Source=adminfix-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";

    private static async Task<List<AdminAuditLog>> AuditAsync(TestFixture fx) =>
        await fx.Db.AdminAuditLogs.AsNoTracking().OrderBy(log => log.Id).ToListAsync();

    // ------------------------------------------------------------- P20 + M14

    [Fact]
    public async Task Job_StaleContextReject_AfterApprove_IsConflict_AndPushesOnce()
    {
        await using var fx = await TestFixture.CreateAsync();
        var adminId = await SignInAdminAsync(fx);
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var owner = await MatchTestData.CreateEmployerAsync(fx, company.Id, "owner20@example.com");
        var job = await MatchTestData.CreateJobAsync(fx, company.Id, [], status: JobStatus.PendingApproval);

        await using var db2 = SecondCtx(fx.Connection);
        _ = await db2.JobPostings.Include(j => j.Company).SingleAsync(j => j.Id == job.Id); // stale tracked copy
        var staleService = new JobAdminService(db2,
            new AdminAuditService(db2, fx.HttpContextAccessor, fx.AuthStateProvider),
            NullLogger<JobAdminService>.Instance);

        var push = new RecordingBroadcaster();
        var service = new JobAdminService(fx.Db, fx.CreateAuditService(),
            NullLogger<JobAdminService>.Instance, null, push);
        Assert.True((await service.ApproveAsync(job.Id, adminId)).Success);
        Assert.Contains(owner.UserId, push.UserIds); // M14: realtime push after commit

        var late = await staleService.RejectAsync(job.Id, adminId, "late");
        Assert.Equal(ServiceErrorType.Conflict, late.ErrorType);

        fx.Db.ChangeTracker.Clear();
        Assert.Equal(JobStatus.Approved, (await fx.Db.JobPostings.AsNoTracking().SingleAsync(j => j.Id == job.Id)).Status);
        Assert.Single(await AuditAsync(fx));
        Assert.Equal(1, await fx.Db.Notifications.CountAsync(n => n.Kind == NotificationKinds.JobReview));
    }

    [Fact]
    public async Task Review_StaleContextHide_IsConflict()
    {
        await using var fx = await TestFixture.CreateAsync();
        var adminId = await SignInAdminAsync(fx);
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var (candidate, _) = await MatchTestData.CreateCandidateAsync(fx, "rev20@example.com");
        var review = new Review { CompanyProfileId = company.Id, CandidateId = candidate.Id, RatingScore = 1, ReviewText = "Abuse" };
        fx.Db.Reviews.Add(review);
        await fx.Db.SaveChangesAsync();

        await using var db2 = SecondCtx(fx.Connection);
        _ = await db2.Reviews.Include(r => r.Company).SingleAsync(r => r.Id == review.Id);
        var staleService = new ReviewAdminService(db2,
            new AdminAuditService(db2, fx.HttpContextAccessor, fx.AuthStateProvider),
            NullLogger<ReviewAdminService>.Instance);

        Assert.True((await fx.CreateReviewAdminService().DeleteAsync(review.Id, adminId, "Harassment")).Success);
        Assert.Equal(ServiceErrorType.Conflict, (await staleService.DeleteAsync(review.Id, adminId, "Harassment")).ErrorType);
        Assert.Single(await AuditAsync(fx));
    }

    // ------------------------------------------------------------- L50 restore

    [Fact]
    public async Task HiddenReview_CanBeRestored_WithAudit()
    {
        await using var fx = await TestFixture.CreateAsync();
        var adminId = await SignInAdminAsync(fx);
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var (candidate, _) = await MatchTestData.CreateCandidateAsync(fx, "rev50@example.com");
        var review = new Review { CompanyProfileId = company.Id, CandidateId = candidate.Id, RatingScore = 2, ReviewText = "Meh" };
        fx.Db.Reviews.Add(review);
        await fx.Db.SaveChangesAsync();
        var service = fx.CreateReviewAdminService();

        Assert.True((await service.DeleteAsync(review.Id, adminId, "Mistake")).Success);
        Assert.True((await service.RestoreAsync(review.Id, adminId)).Success);
        Assert.Equal(ServiceErrorType.Conflict, (await service.RestoreAsync(review.Id, adminId)).ErrorType);

        fx.Db.ChangeTracker.Clear();
        var stored = await fx.Db.Reviews.AsNoTracking().SingleAsync(r => r.Id == review.Id);
        Assert.False(stored.IsDeleted);
        Assert.Null(stored.DeletedAt);
        Assert.Null(stored.DeletedByAdminId);
        Assert.Null(stored.DeletionReason);
        Assert.Equal([AuditActions.ReviewHide, AuditActions.ReviewRestore],
            (await AuditAsync(fx)).Select(log => log.Action));
    }

    // ------------------------------------------------------------- L43 notify

    [Fact]
    public async Task Employer_DeactivateAndReactivate_NotifyEmployer()
    {
        await using var fx = await TestFixture.CreateAsync();
        var adminId = await SignInAdminAsync(fx);
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var employer = await MatchTestData.CreateEmployerAsync(fx, company.Id, "hr43@example.com");
        var push = new RecordingBroadcaster();
        var service = new EmployerAdminService(fx.Db, fx.CreateAuditService(),
            NullLogger<EmployerAdminService>.Instance, TimeProvider.System, push);

        Assert.True((await service.DeactivateAsync(employer.Id, adminId, "Left the company")).Success);
        Assert.True((await service.ReactivateAsync(employer.Id, adminId)).Success);

        fx.Db.ChangeTracker.Clear();
        var notes = await fx.Db.Notifications.AsNoTracking()
            .Where(n => n.UserId == employer.UserId).OrderBy(n => n.Id).ToListAsync();
        Assert.Equal([NotificationKinds.EmployerDeactivated, NotificationKinds.EmployerReactivated],
            notes.Select(n => n.Kind));
        Assert.Contains("Left the company", notes[0].Content);
        Assert.Equal(2, push.UserIds.Count(id => id == employer.UserId));
    }

    [Fact]
    public async Task Employer_SuspendAndReactivate_NotifyEvenWhenUserCurrentlyLocked()
    {
        await using var fx = await TestFixture.CreateAsync();
        var adminId = await SignInAdminAsync(fx);
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var employer = await MatchTestData.CreateEmployerAsync(fx, company.Id, "locked-hr@example.com");
        var employerUser = await fx.Db.Users.SingleAsync(u => u.Id == employer.UserId);
        employerUser.IsActive = false;
        await fx.Db.SaveChangesAsync();
        fx.Db.ChangeTracker.Clear();
        var push = new RecordingBroadcaster();
        var service = new EmployerAdminService(fx.Db, fx.CreateAuditService(),
            NullLogger<EmployerAdminService>.Instance, TimeProvider.System, push);

        Assert.True((await service.DeactivateAsync(employer.Id, adminId, "Suspended")).Success);
        Assert.True((await service.ReactivateAsync(employer.Id, adminId)).Success);

        fx.Db.ChangeTracker.Clear();
        var notes = await fx.Db.Notifications.AsNoTracking()
            .Where(n => n.UserId == employer.UserId).OrderBy(n => n.Id).ToListAsync();
        Assert.Equal([NotificationKinds.EmployerDeactivated, NotificationKinds.EmployerReactivated],
            notes.Select(n => n.Kind));
        // Staged while locked so they appear on unlock; no push to a dead circuit.
        Assert.Empty(push.UserIds);
    }

    // ------------------------------------------------------------- M25 seeder

    [Fact]
    public async Task Seeder_RepairsMissingAdminRoleAndCandidateProfile()
    {
        await using var fx = await TestFixture.CreateAsync();
        var admin = new ApplicationUser { UserName = "seed-admin@example.com", Email = "seed-admin@example.com", EmailConfirmed = true };
        Assert.True((await fx.UserManager.CreateAsync(admin, "Admin123!Pass")).Succeeded);
        var candidateUser = new ApplicationUser { UserName = "seed-cand@example.com", Email = "seed-cand@example.com", EmailConfirmed = true };
        Assert.True((await fx.UserManager.CreateAsync(candidateUser, "Candidate123!")).Succeeded);

        var seed = new SeedOptions
        {
            Admins = [new SeedAdminAccount { Email = "seed-admin@example.com", Password = "Admin123!Pass" }],
            CandidateEmail = "seed-cand@example.com",
            CandidatePassword = "Candidate123!"
        };
        await IdentitySeeder.SeedAsync(fx.RoleManager, fx.UserManager, fx.Db, seed, NullLogger.Instance);

        Assert.True(await fx.UserManager.IsInRoleAsync(admin, AppRoles.Admin));
        var loaded = await fx.UserManager.FindByEmailAsync("seed-cand@example.com");
        Assert.NotNull(loaded);
        Assert.True(await fx.UserManager.IsInRoleAsync(loaded!, AppRoles.Candidate));
        Assert.True(await fx.Db.Candidates.AnyAsync(c => c.UserId == loaded!.Id));
    }

    // ------------------------------------------------------------- P22 erasure race

    private sealed class FlipToActiveInterceptor(string cs, int employerId) : DbCommandInterceptor
    {
        private int done;
        public int Flips;
        public int Rows;

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken)
        {
            if (command.CommandText.Contains("SnapshotFileUrl", StringComparison.Ordinal) && Interlocked.Exchange(ref done, 1) == 0)
            {
                await using var db2 = NamedCtx(cs);
                Rows = await db2.Database.ExecuteSqlRawAsync(
                    "UPDATE \"Employers\" SET \"MembershipStatus\" = 1 WHERE \"Id\" = {0}",
                    new object[] { employerId }, cancellationToken);
                Flips++;
            }
            return result;
        }
    }

    [Fact]
    public async Task Anonymize_EmployerActivatedMidErasure_RollsBackWithConflict()
    {
        var cs = NamedCs();
        await using var fx = await TestFixture.CreateAsync(sqliteConnectionString: cs);
        await SignInAdminAsync(fx);
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var (candidate, _) = await MatchTestData.CreateCandidateAsync(fx, "alice22@example.com");
        // Dual profile on the candidate's own account: a pending join request.
        var pending = new Employer
        {
            UserId = candidate.UserId, CompanyProfileId = company.Id, FullName = "Alice Nguyen",
            MembershipStatus = MembershipStatus.Pending
        };
        fx.Db.Employers.Add(pending);
        await fx.Db.SaveChangesAsync();

        var flipper = new FlipToActiveInterceptor(cs, pending.Id);
        await using var db = NamedCtx(cs, flipper);
        var privacy = new AdminPrivacyService(db,
            new AdminAuditService(db, fx.HttpContextAccessor, fx.AuthStateProvider),
            new StubStorage(), NullLogger<AdminPrivacyService>.Instance);
        var result = await privacy.AnonymizeCandidateAsync(candidate.UserId, "Ticket 22", "alice22@example.com");

        Assert.Equal(1, flipper.Flips);
        Assert.Equal(1, flipper.Rows);
        Assert.Equal(ServiceErrorType.Conflict, result.ErrorType);
        fx.Db.ChangeTracker.Clear();
        Assert.True(await fx.Db.Employers.AnyAsync(e => e.Id == pending.Id && e.MembershipStatus == MembershipStatus.Active));
        Assert.False(AdminPrivacyService.IsAnonymizedEmail(
            (await fx.Db.Users.AsNoTracking().SingleAsync(u => u.Id == candidate.UserId)).Email));
    }

    // ------------------------------------------------------------- round-2 gap/race tests

    private sealed class GapInsertInterceptor(string cs, int candidateId, string userId, int companyId) : DbCommandInterceptor
    {
        private int done;

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken)
        {
            if (command.CommandText.Contains("SnapshotFileUrl", StringComparison.Ordinal) && Interlocked.Exchange(ref done, 1) == 0)
            {
                await using var db2 = NamedCtx(cs);
                db2.Resumes.Add(new Resume { CandidateId = candidateId, Title = "Gap", FileUrl = "/uploads/cv/1/gap.pdf" });
                db2.Employers.Add(new Employer
                {
                    UserId = userId, CompanyProfileId = companyId, FullName = "Gap Joiner",
                    MembershipStatus = MembershipStatus.Pending
                });
                await db2.SaveChangesAsync(cancellationToken);
            }
            return result;
        }
    }

    [Fact]
    public async Task Anonymize_GapCreatedResumeFileAndJoinRow_AreErased()
    {
        var cs = NamedCs();
        await using var fx = await TestFixture.CreateAsync(sqliteConnectionString: cs);
        await SignInAdminAsync(fx);
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var (candidate, _) = await MatchTestData.CreateCandidateAsync(fx, "gap22@example.com");

        var storage = new StubStorage();
        await using var db = NamedCtx(cs, new GapInsertInterceptor(cs, candidate.Id, candidate.UserId, company.Id));
        var privacy = new AdminPrivacyService(db,
            new AdminAuditService(db, fx.HttpContextAccessor, fx.AuthStateProvider),
            storage, NullLogger<AdminPrivacyService>.Instance);
        var result = await privacy.AnonymizeCandidateAsync(candidate.UserId, "Ticket gap", "gap22@example.com");

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Contains("/uploads/cv/1/gap.pdf", storage.Deleted);
        fx.Db.ChangeTracker.Clear();
        Assert.False(await fx.Db.Employers.AnyAsync(e => e.UserId == candidate.UserId));
        Assert.False(await fx.Db.Resumes.AnyAsync(r => r.FileUrl == "/uploads/cv/1/gap.pdf"));
    }

    [Fact]
    public async Task Review_Hide_RacingDismiss_DoesNotFlipDismissedToUpheld()
    {
        await using var fx = await TestFixture.CreateAsync();
        var adminId = await SignInAdminAsync(fx);
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var (candidate, _) = await MatchTestData.CreateCandidateAsync(fx, "rev4@example.com");
        var reporter = await fx.SeedUserAsync("reporter4@example.com", "Str0ng!Pass1", AppRoles.Candidate);
        var review = new Review { CompanyProfileId = company.Id, CandidateId = candidate.Id, RatingScore = 1, ReviewText = "Abuse" };
        fx.Db.Reviews.Add(review);
        await fx.Db.SaveChangesAsync();
        var report = new ReviewReport
        {
            ReviewId = review.Id, ReporterUserId = reporter.Id,
            Reason = ReviewReportReason.Spam, Details = "spam"
        };
        fx.Db.ReviewReports.Add(report);
        await fx.Db.SaveChangesAsync();

        await using var db2 = SecondCtx(fx.Connection);
        _ = await db2.Reviews.Include(r => r.Company).SingleAsync(r => r.Id == review.Id);
        _ = await db2.ReviewReports.ToListAsync();
        var staleService = new ReviewAdminService(db2,
            new AdminAuditService(db2, fx.HttpContextAccessor, fx.AuthStateProvider),
            NullLogger<ReviewAdminService>.Instance);

        Assert.True((await fx.CreateReviewAdminService().DismissReportsAsync(review.Id, adminId, "ok")).Success);
        Assert.True((await staleService.DeleteAsync(review.Id, adminId, "hide")).Success);

        fx.Db.ChangeTracker.Clear();
        Assert.Equal(ReviewReportStatus.Dismissed,
            (await fx.Db.ReviewReports.AsNoTracking().SingleAsync(r => r.Id == report.Id)).Status);
        var actions = (await AuditAsync(fx)).Select(log => log.Action).ToList();
        Assert.Contains(AuditActions.ReviewReportsDismiss, actions);
        Assert.Contains(AuditActions.ReviewHide, actions);
    }

    [Fact]
    public async Task JobRemove_UsesFreshApplications_NotStaleCollection()
    {
        await using var fx = await TestFixture.CreateAsync();
        var adminId = await SignInAdminAsync(fx);
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var job = await MatchTestData.CreateJobAsync(fx, company.Id, []);
        var (candidate1, resume1) = await MatchTestData.CreateCandidateAsync(fx, "fresh1@example.com");
        var app1 = await MatchTestData.CreateApplicationAsync(fx, job, resume1, candidate1, ApplicationStatus.Pending);
        _ = await fx.Db.JobPostings.Include(j => j.Applications).ThenInclude(a => a.Candidate)
            .SingleAsync(j => j.Id == job.Id); // stale tracked collection on the service context

        await using var db2 = SecondCtx(fx.Connection);
        var row1 = await db2.Applications.SingleAsync(a => a.Id == app1.Id);
        row1.CurrentStatus = ApplicationStatus.Withdrawn;
        await db2.SaveChangesAsync();
        var (candidate2, resume2) = await MatchTestData.CreateCandidateAsync(fx, "fresh2@example.com");
        var app2 = new hotjob.Models.Application.Application
        {
            JobPostingId = job.Id, CandidateId = candidate2.Id, ResumeId = resume2.Id,
            CurrentStatus = ApplicationStatus.Pending
        };
        db2.Applications.Add(app2);
        await db2.SaveChangesAsync();
        var app2Id = app2.Id;

        var result = await fx.CreateJobAdminService().RemoveAsync(job.Id, adminId, "scam");
        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal(1, result.Data);

        fx.Db.ChangeTracker.Clear();
        Assert.Equal(ApplicationStatus.Withdrawn,
            (await fx.Db.Applications.AsNoTracking().SingleAsync(a => a.Id == app1.Id)).CurrentStatus);
        Assert.Equal(ApplicationStatus.Rejected,
            (await fx.Db.Applications.AsNoTracking().SingleAsync(a => a.Id == app2Id)).CurrentStatus);
        Assert.False(await fx.Db.ApplicationStatusHistories.AnyAsync(h => h.ApplicationId == app1.Id && h.Status == ApplicationStatus.Rejected));
    }

    [Fact]
    public async Task JobClosureAdmin_WithdrawnSinceReload_IsSkipped()
    {
        await using var fx = await TestFixture.CreateAsync();
        var adminId = await SignInAdminAsync(fx);
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var job = await MatchTestData.CreateJobAsync(fx, company.Id, []);
        var (candidate, resume) = await MatchTestData.CreateCandidateAsync(fx, "closurecond@example.com");
        var app = await MatchTestData.CreateApplicationAsync(fx, job, resume, candidate, ApplicationStatus.Pending);

        var trackedJob = await fx.Db.JobPostings.SingleAsync(row => row.Id == job.Id);
        var trackedApp = await fx.Db.Applications.Include(row => row.Candidate).SingleAsync(row => row.Id == app.Id);
        // DB row withdrawn behind the tracked entity's back; the tracked copy still reads Pending.
        await fx.Db.Applications.Where(row => row.Id == app.Id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.CurrentStatus, ApplicationStatus.Withdrawn));
        Assert.Equal(ApplicationStatus.Pending, trackedApp.CurrentStatus);

        var result = await JobClosure.RejectOpenApplicationsForAdminAsync(
            fx.Db, trackedJob, [trackedApp], adminId, ApplicationHistoryNotes.JobRemovedByAdmin, DateTime.UtcNow, CancellationToken.None);
        await fx.Db.SaveChangesAsync();

        Assert.Equal(0, result.Rejected);
        Assert.Empty(result.CandidateUserIds);
        fx.Db.ChangeTracker.Clear();
        Assert.Equal(ApplicationStatus.Withdrawn,
            (await fx.Db.Applications.AsNoTracking().SingleAsync(row => row.Id == app.Id)).CurrentStatus);
        Assert.False(await fx.Db.ApplicationStatusHistories.AnyAsync(history => history.ApplicationId == app.Id));
        Assert.False(await fx.Db.Notifications.AnyAsync(notification => notification.UserId == candidate.UserId && notification.Title == "Application closed"));
    }

    [Fact]
    public async Task JobClosureAdmin_AdvancedToAnotherOpenStatusSinceReload_IsStillClosed()
    {
        await using var fx = await TestFixture.CreateAsync();
        var adminId = await SignInAdminAsync(fx);
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var job = await MatchTestData.CreateJobAsync(fx, company.Id, []);
        var (candidate, resume) = await MatchTestData.CreateCandidateAsync(fx, "closureadv@example.com");
        var app = await MatchTestData.CreateApplicationAsync(fx, job, resume, candidate, ApplicationStatus.Pending);

        var trackedJob = await fx.Db.JobPostings.SingleAsync(row => row.Id == job.Id);
        var trackedApp = await fx.Db.Applications.Include(row => row.Candidate).SingleAsync(row => row.Id == app.Id);
        // DB row advanced Pending -> Interviewing behind the tracked entity's back.
        await fx.Db.Applications.Where(row => row.Id == app.Id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.CurrentStatus, ApplicationStatus.Interviewing));
        Assert.Equal(ApplicationStatus.Pending, trackedApp.CurrentStatus);

        var result = await JobClosure.RejectOpenApplicationsForAdminAsync(
            fx.Db, trackedJob, [trackedApp], adminId, ApplicationHistoryNotes.JobRemovedByAdmin, DateTime.UtcNow, CancellationToken.None);
        await fx.Db.SaveChangesAsync();

        Assert.Equal(1, result.Rejected);
        Assert.Equal([candidate.UserId], result.CandidateUserIds);
        fx.Db.ChangeTracker.Clear();
        Assert.Equal(ApplicationStatus.Rejected,
            (await fx.Db.Applications.AsNoTracking().SingleAsync(row => row.Id == app.Id)).CurrentStatus);
        Assert.True(await fx.Db.ApplicationStatusHistories.AnyAsync(history => history.ApplicationId == app.Id && history.Status == ApplicationStatus.Rejected));
    }

    private sealed class RivalCategoryInterceptor : DbCommandInterceptor
    {
        private int done;

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken)
        {
            if (command.CommandText.Contains("INSERT INTO", StringComparison.Ordinal)
                && command.CommandText.Contains("JobCategories", StringComparison.Ordinal)
                && Interlocked.Exchange(ref done, 1) == 0
                && eventData.Context is ApplicationDbContext db)
            {
                await db.Database.ExecuteSqlRawAsync(
                    "INSERT INTO JobCategories (Name, Description) VALUES ('RaceNameX', NULL)", cancellationToken);
            }
            return result;
        }
    }

    [Fact]
    public async Task CategoryCreate_RacingDuplicateName_MapsToConflict()
    {
        var cs = NamedCs();
        await using var fx2 = await TestFixture.CreateAsync(sqliteConnectionString: cs);
        await SignInAdminAsync(fx2);
        await using var db = NamedCtx(cs, new RivalCategoryInterceptor());
        var service = new CategoryAdminService(db,
            new AdminAuditService(db, fx2.HttpContextAccessor, fx2.AuthStateProvider));

        var result = await service.CreateAsync(new SaveCategoryRequest { Name = "RaceNameX" });
        Assert.Equal(ServiceErrorType.Conflict, result.ErrorType);
    }
    // ------------------------------------------------------------- P23 delete races

    // Inserts on the service's own context/transaction (a second SQLite connection would
    // hit the table lock). The row is rolled back with the guarded delete, so these tests
    // assert Conflict + parent survival; in production the other transaction committed it.
    private sealed class InsertOnDeleteInterceptor(Func<ApplicationDbContext, Task> insert) : DbCommandInterceptor
    {
        private int done;

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken)
        {
            if (Interlocked.Exchange(ref done, 1) == 0
                && command.CommandText.Contains("DELETE FROM", StringComparison.Ordinal)
                && eventData.Context is ApplicationDbContext db)
            {
                await insert(db);
            }
            return result;
        }
    }

    [Fact]
    public async Task DeleteJob_ApplicationInsertedMidway_IsConflictAndSurvives()
    {
        var cs = NamedCs();
        await using var fx = await TestFixture.CreateAsync(sqliteConnectionString: cs);
        await SignInAdminAsync(fx);
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var job = await MatchTestData.CreateJobAsync(fx, company.Id, []);
        var (candidate, resume) = await MatchTestData.CreateCandidateAsync(fx, "app23@example.com");

        await using var db = NamedCtx(cs, new InsertOnDeleteInterceptor(async db2 =>
        {
            db2.Applications.Add(new Application
            {
                JobPostingId = job.Id, CandidateId = candidate.Id, ResumeId = resume.Id,
                CurrentStatus = ApplicationStatus.Pending
            });
            await db2.SaveChangesAsync();
        }));
        var service = new AdminService(db, fx.UserManager, fx.RoleManager,
            new AdminAuditService(db, fx.HttpContextAccessor, fx.AuthStateProvider));

        var result = await service.DeleteJobAsync(job.Id);
        Assert.Equal(ServiceErrorType.Conflict, result.ErrorType);
        Assert.True(await fx.Db.JobPostings.AsNoTracking().AnyAsync(j => j.Id == job.Id));
    }

    [Fact]
    public async Task DeleteCategory_MappingInsertedMidway_IsConflictAndSurvives()
    {
        var cs = NamedCs();
        await using var fx = await TestFixture.CreateAsync(sqliteConnectionString: cs);
        await SignInAdminAsync(fx);
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var job = await MatchTestData.CreateJobAsync(fx, company.Id, []);
        var category = new JobCategory { Name = "RaceCat" };
        fx.Db.JobCategories.Add(category);
        await fx.Db.SaveChangesAsync();

        await using var db = NamedCtx(cs, new InsertOnDeleteInterceptor(async db2 =>
        {
            db2.JobCategoryMappings.Add(new JobCategoryMapping { JobPostingId = job.Id, JobCategoryId = category.Id });
            await db2.SaveChangesAsync();
        }));
        var service = new CategoryAdminService(db,
            new AdminAuditService(db, fx.HttpContextAccessor, fx.AuthStateProvider));

        var result = await service.DeleteAsync(category.Id);
        Assert.Equal(ServiceErrorType.Conflict, result.ErrorType);
        Assert.True(await fx.Db.JobCategories.AsNoTracking().AnyAsync(c => c.Id == category.Id));
    }

    // ------------------------------------------------------------- L44 files + scrub

    [Fact]
    public async Task Anonymize_FileFailureCounted_AndAuditPiiScrubbedFromAllFields()
    {
        await using var fx = await TestFixture.CreateAsync();
        var adminId = await SignInAdminAsync(fx);
        var user = await fx.SeedUserAsync("alice44@example.com", "Str0ng!Pass1", AppRoles.Candidate);
        var candidate = new Candidate { UserId = user.Id, FullName = "Alice Nguyen", Address = "12 Le Loi" };
        fx.Db.Candidates.Add(candidate);
        await fx.Db.SaveChangesAsync();
        fx.Db.Resumes.AddRange(
            new Resume { CandidateId = candidate.Id, Title = "A", FileUrl = "/uploads/cv/1/a.pdf", IsPrimary = true },
            new Resume { CandidateId = candidate.Id, Title = "B", FileUrl = "/uploads/cv/1/b.pdf" });
        fx.Db.AdminAuditLogs.Add(new AdminAuditLog
        {
            AdminUserId = adminId, AdminEmail = "alice44@example.com", Action = AuditActions.UserLock,
            TargetType = AuditTargetTypes.User, TargetId = user.Id,
            Detail = "Emailed alice44@example.com about Alice Nguyen"
        });
        await fx.Db.SaveChangesAsync();

        var privacy = new AdminPrivacyService(fx.Db, fx.CreateAuditService(),
            new StubStorage("/uploads/cv/1/a.pdf"), NullLogger<AdminPrivacyService>.Instance);
        var result = await privacy.AnonymizeCandidateAsync(user.Id,
            "Ticket #42 from alice44@example.com (Alice Nguyen) at 12 Le Loi, call 0901234567, alt (090) 123-4567 or +1 415 555 0132", "alice44@example.com");

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal(1, result.Data!.FilesDeleted);
        Assert.Equal(1, result.Data.FilesFailed);
        fx.Db.ChangeTracker.Clear();
        var logs = await AuditAsync(fx);
        Assert.All(logs, log =>
        {
            Assert.DoesNotContain("alice44@example.com", log.Detail ?? string.Empty);
            Assert.DoesNotContain("Alice Nguyen", log.Detail ?? string.Empty);
            Assert.DoesNotContain("0901234567", log.Detail ?? string.Empty);
            Assert.DoesNotContain("123-4567", log.Detail ?? string.Empty);
            Assert.DoesNotContain("415 555 0132", log.Detail ?? string.Empty);
            Assert.DoesNotContain("12 Le Loi", log.Detail ?? string.Empty);
            Assert.DoesNotContain("alice44@example.com", log.AdminEmail);
        });
        Assert.Contains("Ticket #42", logs.Single(log => log.Action == AuditActions.UserAnonymize).Detail);
    }

    // ------------------------------------------------------------- L45 erased premium

    [Fact]
    public async Task GrantPremium_ErasedPlaceholder_IsConflictWithNoPayment()
    {
        await using var fx = await TestFixture.CreateAsync();
        await DatabaseSeeder.SeedAsync(fx.Db, NullLogger.Instance);
        await SignInAdminAsync(fx);
        var user = await fx.SeedUserAsync("alice45@example.com", "Str0ng!Pass1", AppRoles.Candidate);
        var candidate = new Candidate { UserId = user.Id, FullName = "Alice Nguyen" };
        fx.Db.Candidates.Add(candidate);
        await fx.Db.SaveChangesAsync();
        candidate.PremiumUntil = DateTime.UtcNow.AddDays(30);
        await fx.Db.SaveChangesAsync();

        var privacy = new AdminPrivacyService(fx.Db, fx.CreateAuditService(),
            new StubStorage(), NullLogger<AdminPrivacyService>.Instance);
        Assert.True((await privacy.AnonymizeCandidateAsync(user.Id, "Ticket 45", "alice45@example.com")).Success);

        var billing = new AdminBillingService(fx.Db, fx.CreateAuditService(),
            Options.Create(new BillingOptions()), new VnPayService(Options.Create(new VnPayOptions())),
            NullLogger<AdminBillingService>.Instance);
        var granted = await billing.GrantCandidatePremiumAsync(user.Id, Plan.PremiumMonthlyCode, "prize");
        Assert.Equal(ServiceErrorType.Conflict, granted.ErrorType);
        Assert.False(await fx.Db.Payments.AsNoTracking().AnyAsync());
        fx.Db.ChangeTracker.Clear();
        Assert.Null((await fx.Db.Candidates.AsNoTracking().SingleAsync(c => c.Id == candidate.Id)).PremiumUntil);
    }

    // ------------------------------------------------------------- L47 Vietnam day

    [Fact]
    public async Task AuditLogs_DateBounds_AreVietnamCalendarDays()
    {
        await using var fx = await TestFixture.CreateAsync();
        fx.Db.AdminAuditLogs.Add(new AdminAuditLog
        {
            AdminUserId = "a", AdminEmail = "a@example.com", Action = AuditActions.JobDelete,
            TargetType = AuditTargetTypes.Job, TargetId = "1",
            CreatedAt = new DateTime(2026, 12, 12, 18, 0, 0, DateTimeKind.Utc) // 13 Dec 01:00 in Vietnam
        });
        await fx.Db.SaveChangesAsync();
        var service = fx.CreateAuditService();

        var on13th = await service.GetLogsAsync(1, 20, from: new DateTime(2026, 12, 13), to: new DateTime(2026, 12, 13));
        var on12th = await service.GetLogsAsync(1, 20, from: new DateTime(2026, 12, 12), to: new DateTime(2026, 12, 12));
        Assert.Equal(1, on13th.Data!.TotalCount);
        Assert.Equal(0, on12th.Data!.TotalCount);
    }

    // ------------------------------------------------------------- L48 unique-only catch

    [Fact]
    public async Task CategoryCreate_AuditFailure_PropagatesInsteadOfNameConflict()
    {
        await using var fx = await TestFixture.CreateAsync();
        await SignInAdminAsync(fx);
        await fx.Db.Database.ExecuteSqlRawAsync(
            "CREATE TRIGGER FailAudit BEFORE INSERT ON AdminAuditLogs BEGIN SELECT RAISE(ABORT, 'boom'); END;");
        var service = new CategoryAdminService(fx.Db, fx.CreateAuditService());

        await Assert.ThrowsAsync<DbUpdateException>(() =>
            service.CreateAsync(new SaveCategoryRequest { Name = "NewCat48" }));
    }

    // ------------------------------------------------------------- L51 trimmed search

    [Fact]
    public async Task ListSearchTerms_AreTrimmed()
    {
        await using var fx = await TestFixture.CreateAsync();
        await MatchTestData.CreateCandidateAsync(fx, "alice51@example.com");
        var company = await MatchTestData.CreateCompanyAsync(fx);
        company.CompanyName = "Acme51";
        await fx.Db.SaveChangesAsync();

        var users = await fx.CreateAdminService().GetUsersAsync(
            new AdminUserQuery { Search = "  alice51  ", Page = 1, PageSize = 20 });
        Assert.Equal(1, users.Data!.TotalCount);

        var companies = await fx.CreateCompanyAdminService().ListAsync(search: "  acme51  ");
        Assert.Equal(1, companies.Data!.TotalCount);
    }

    // ------------------------------------------------------------- P25 primary index + parallel cap

    [Fact]
    public async Task Resume_SecondPrimary_ViolatesGeneratedColumnUniqueIndex()
    {
        await using var fx = await TestFixture.CreateAsync();
        var user = await fx.SeedUserAsync("prim25@example.com", "Str0ng!Pass1", AppRoles.Candidate);
        var candidate = new Candidate { UserId = user.Id, FullName = "Prim" };
        fx.Db.Candidates.Add(candidate);
        await fx.Db.SaveChangesAsync();
        var primary = new Resume { CandidateId = candidate.Id, Title = "One", IsPrimary = true };
        fx.Db.Resumes.Add(primary);
        await fx.Db.SaveChangesAsync();
        var primaryId = primary.Id;
        var spare = new Resume { CandidateId = candidate.Id, Title = "Spare" };
        fx.Db.Resumes.Add(spare);
        await fx.Db.SaveChangesAsync();
        var spareId = spare.Id;
        fx.Db.ChangeTracker.Clear();
        Assert.Equal(candidate.Id, (await fx.Db.Resumes.AsNoTracking().SingleAsync(r => r.Id == primaryId)).PrimaryCandidateId);
        Assert.Null((await fx.Db.Resumes.AsNoTracking().SingleAsync(r => r.Id == spareId)).PrimaryCandidateId);

        fx.Db.Resumes.Add(new Resume { CandidateId = candidate.Id, Title = "Two", IsPrimary = true });
        await Assert.ThrowsAsync<DbUpdateException>(() => fx.Db.SaveChangesAsync());
    }

    [Fact]
    public async Task Resume_ParallelCreates_NeverExceedCapOrTwoPrimaries()
    {
        var cs = NamedCs();
        await using var fx = await TestFixture.CreateAsync(sqliteConnectionString: cs);
        var user = await fx.SeedUserAsync("cap25@example.com", "Str0ng!Pass1", AppRoles.Candidate);
        var candidate = new Candidate { UserId = user.Id, FullName = "Cap" };
        fx.Db.Candidates.Add(candidate);
        await fx.Db.SaveChangesAsync();
        for (var i = 0; i < 4; i++)
            fx.Db.Resumes.Add(new Resume { CandidateId = candidate.Id, Title = $"R{i}" });
        await fx.Db.SaveChangesAsync();

        await using var dbA = NamedCtx(cs);
        await using var dbB = NamedCtx(cs);
        var svcA = new ResumeService(dbA, new StubStorage(), TimeProvider.System, NullLogger<ResumeService>.Instance, new FakeResumeParserService());
        var svcB = new ResumeService(dbB, new StubStorage(), TimeProvider.System, NullLogger<ResumeService>.Instance, new FakeResumeParserService());
        var skill = new Skill { Name = "ParallelSkill25" };
        fx.Db.Skills.Add(skill);
        await fx.Db.SaveChangesAsync();
        ResumeInput Input(string title) => new()
        {
            Title = title,
            Skills = [new ResumeSkillInput { SkillId = skill.Id }]
        };
        var results = await Task.WhenAll(
            svcA.CreateAsync(user.Id, Input("Parallel A")),
            svcB.CreateAsync(user.Id, Input("Parallel B")));

        Assert.Single(results, r => r.Success);
        fx.Db.ChangeTracker.Clear();
        var resumes = await fx.Db.Resumes.AsNoTracking().Where(r => r.CandidateId == candidate.Id).ToListAsync();
        Assert.Equal(5, resumes.Count);
        Assert.Single(resumes, r => r.IsPrimary);
    }

    // ------------------------------------------------------------- P7 + L49 (source-level)

    private static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "hotjob.slnx")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        return directory!.FullName;
    }

    [Fact]
    public void AdminPages_CarryAuthorizeAdminAttribute()
    {
        var adminDir = Path.Combine(RepoRoot(), "hotjob", "Components", "Pages", "Admin");
        var routed = 0;
        foreach (var file in Directory.EnumerateFiles(adminDir, "*.razor"))
        {
            var text = File.ReadAllText(file);
            if (!text.Contains("@page", StringComparison.Ordinal))
                continue;
            routed++;
            Assert.Contains("@attribute [Authorize(Roles = \"Admin\")]", text);
        }
        Assert.True(routed >= 17, $"Expected at least 17 routed admin pages, found {routed}.");
    }

    [Fact]
    public void TemporaryPassword_HasHideButtonTimerAndDispose()
    {
        var text = File.ReadAllText(Path.Combine(RepoRoot(), "hotjob", "Components", "Pages", "Admin", "AdminUserDetail.razor"));
        Assert.Contains("HideTemporaryPassword", text);
        Assert.Contains("TimeSpan.FromSeconds(60)", text);
        Assert.Contains("@implements IDisposable", text);
    }
}