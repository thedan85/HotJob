using System.Data.Common;
using hotjob.Data;
using hotjob.Models;
using hotjob.Models.Application;
using hotjob.Models.Job;
using hotjob.Models.Users;
using hotjob.Services.Admin;
using hotjob.Services.Candidate;
using hotjob.Services.Common;
using hotjob.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;

namespace hotjob.Tests.AdminTests;

/// <summary>
/// Rejecting or deactivating a company takes its jobs off the market: open applications on
/// those jobs are auto-rejected and scheduled interviews cancelled, as on job removal.
/// </summary>
public sealed class AdminCompanyClosureCascadeTests
{
    private const string AdminEmail = "moderator@example.com";

    private static async Task<string> SignInAdminAsync(TestFixture fx)
    {
        var admin = await fx.SeedUserAsync(AdminEmail, role: AppRoles.Admin);
        fx.SignInAdminOnCircuit(admin.Id, AdminEmail);
        return admin.Id;
    }

    [Theory]
    [InlineData("reject", ApplicationHistoryNotes.CompanyRejectedByAdmin, NotificationKinds.CompanyRejected)]
    [InlineData("deactivate", ApplicationHistoryNotes.CompanyDeactivatedByAdmin, NotificationKinds.CompanySuspended)]
    public async Task CompanyRejectOrDeactivate_ClosesJobApplications(string action, string expectedNote, string expectedEmployerKind)
    {
        await using var fx = await TestFixture.CreateAsync();
        var adminId = await SignInAdminAsync(fx);
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var owner = await MatchTestData.CreateEmployerAsync(fx, company.Id, "owner@example.com");
        var job = await MatchTestData.CreateJobAsync(fx, company.Id, [], title: "Backend dev");
        var (pendingCandidate, pendingResume) = await MatchTestData.CreateCandidateAsync(fx, "c1@example.com", ("C#", 2));
        var (interviewingCandidate, interviewingResume) = await MatchTestData.CreateCandidateAsync(fx, "c2@example.com", ("C#", 3));
        var (offeredCandidate, offeredResume) = await MatchTestData.CreateCandidateAsync(fx, "c3@example.com", ("C#", 4));
        var pending = await MatchTestData.CreateApplicationAsync(fx, job, pendingResume, pendingCandidate, ApplicationStatus.Pending);
        var interviewing = await MatchTestData.CreateApplicationAsync(fx, job, interviewingResume, interviewingCandidate, ApplicationStatus.Interviewing);
        var offered = await MatchTestData.CreateApplicationAsync(fx, job, offeredResume, offeredCandidate, ApplicationStatus.Offered);
        var interview = new Interview
        {
            ApplicationId = interviewing.Id,
            InterviewDate = DateTime.UtcNow.AddDays(2),
            LocationOrLink = "Zoom",
            Status = InterviewStatus.Scheduled
        };
        fx.Db.Interviews.Add(interview);
        await fx.Db.SaveChangesAsync();
        fx.Db.ChangeTracker.Clear();

        var service = fx.CreateCompanyAdminService();
        var result = action == "reject"
            ? await service.RejectAsync(company.Id, adminId, "Fake licence.")
            : await service.DeactivateAsync(company.Id, adminId, "Fraud reports.");

        Assert.True(result.Success, string.Join("; ", result.Errors));
        fx.Db.ChangeTracker.Clear();
        var storedCompany = await fx.Db.CompanyProfiles.AsNoTracking().SingleAsync(c => c.Id == company.Id);
        if (action == "reject")
            Assert.Equal(CompanyStatus.Rejected, storedCompany.Status);
        else
            Assert.False(storedCompany.IsActive);

        var applications = await fx.Db.Applications.AsNoTracking().ToDictionaryAsync(a => a.Id, a => a.CurrentStatus);
        Assert.Equal(ApplicationStatus.Rejected, applications[pending.Id]);
        Assert.Equal(ApplicationStatus.Rejected, applications[interviewing.Id]);
        Assert.Equal(ApplicationStatus.Offered, applications[offered.Id]);

        var storedInterview = await fx.Db.Interviews.AsNoTracking().SingleAsync(i => i.Id == interview.Id);
        Assert.Equal(InterviewStatus.Cancelled, storedInterview.Status);
        Assert.Equal(1L, storedInterview.Revision);

        var history = await fx.Db.ApplicationStatusHistories.AsNoTracking().ToListAsync();
        Assert.Equal(2, history.Count);
        Assert.All(history, row =>
        {
            Assert.Equal(expectedNote, row.Notes);
            Assert.Equal(adminId, row.ChangedByUserId);
        });

        var notifications = await fx.Db.Notifications.AsNoTracking().ToListAsync();
        Assert.Equal(2, notifications.Count(n => n.Title == "Application closed"));
        Assert.All(notifications.Where(n => n.Title == "Application closed"),
            n => Assert.Equal(job.Id, n.RelatedJobPostingId));
        var employerNote = Assert.Single(notifications, n => n.UserId == owner.UserId);
        Assert.Equal(expectedEmployerKind, employerNote.Kind);
        Assert.DoesNotContain(notifications, n => n.UserId == offeredCandidate.UserId);
    }

    // shortcut: SQLite shared-cache has no row locks or REPEATABLE READ read views, so this
    // two-context race cannot reproduce the MySQL snapshot/lock behaviour exactly; upgrade
    // to a two-connection MySQL integration test when MySQL test infrastructure exists.
    [Fact]
    public async Task DeactivateCompany_ApplicationCommittedDuringDecision_IsClosed()
    {
        var connectionString =
            $"Data Source=company-race-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        await using var fx = await TestFixture.CreateAsync(sqliteConnectionString: connectionString);
        var adminId = await SignInAdminAsync(fx);
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var owner = await MatchTestData.CreateEmployerAsync(fx, company.Id, "owner@example.com");
        var job = await MatchTestData.CreateJobAsync(fx, company.Id, [], title: "Backend dev");
        var (candidate, resume) = await MatchTestData.CreateCandidateAsync(fx, "race@example.com", ("C#", 2));
        fx.Db.ChangeTracker.Clear();

        // Real ApplyAsync, paused by the gate immediately after it touch-locks the job row
        // inside its transaction (company share lock already taken). The job has no
        // pre-existing application, so only the lock ordering can save this application.
        var gate = new GateAfterJobLockInterceptor();
        var applyOptions = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connectionString).AddInterceptors(gate).Options;
        await using var applyDb = new ApplicationDbContext(applyOptions);
        var applySvc = new ApplicationService(applyDb, TimeProvider.System, NullLogger<ApplicationService>.Instance);
        var applyTask = Task.Run(() => applySvc.ApplyAsync(candidate.UserId, job.Id, resume.Id, null));
        await gate.Locked.Task.WaitAsync(TimeSpan.FromSeconds(30));

        var companyOptions = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connectionString).Options;
        await using var companyDb = new ApplicationDbContext(companyOptions);
        var companySvc = new CompanyAdminService(
            companyDb,
            new AdminAuditService(companyDb, fx.HttpContextAccessor, fx.AuthStateProvider),
            NullLogger<CompanyAdminService>.Instance,
            TimeProvider.System);
        var companyTask = Task.Run(() => companySvc.DeactivateAsync(company.Id, adminId, "Fraud reports."));
        await Task.Delay(500);
        Assert.False(companyTask.IsCompleted, "Company decision finished while ApplyAsync held its locks.");
        gate.Release.TrySetResult();

        var applyResult = await applyTask.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(applyResult.Success, string.Join("; ", applyResult.Errors));
        var companyResult = await companyTask.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(companyResult.Success, string.Join("; ", companyResult.Errors));

        fx.Db.ChangeTracker.Clear();
        var app = Assert.Single(await fx.Db.Applications.AsNoTracking()
            .Where(application => application.JobPostingId == job.Id).ToListAsync());
        Assert.Equal(ApplicationStatus.Rejected, app.CurrentStatus);
        var history = Assert.Single(await fx.Db.ApplicationStatusHistories.AsNoTracking().ToListAsync(),
            row => row.Status == ApplicationStatus.Rejected);
        Assert.Equal(app.Id, history.ApplicationId);
        Assert.Equal(ApplicationHistoryNotes.CompanyDeactivatedByAdmin, history.Notes);
        var note = Assert.Single(await fx.Db.Notifications.AsNoTracking()
            .Where(n => n.UserId == candidate.UserId).ToListAsync());
        Assert.Equal("Application closed", note.Title);
        Assert.Equal(job.Id, note.RelatedJobPostingId);
        Assert.Contains(await fx.Db.Notifications.AsNoTracking().ToListAsync(), n => n.UserId == owner.UserId);
    }

    // shortcut: SQLite has no REPEATABLE READ read view to go stale, so this proves the
    // admin-first ordering and outcome on file-backed SQLite only (readers pass under
    // RESERVED, writers busy-wait); upgrade to a two-connection MySQL test (real RR
    // snapshot vs the READ COMMITTED recheck) when MySQL test infrastructure exists.
    [Fact]
    public async Task DeactivateCompany_CommittedWhileApplyWaits_ApplyFailsAndInsertsNothing()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"hotjob-company-adminfirst-{Guid.NewGuid():N}.db");
        var connectionString = $"Data Source={dbPath}";
        var fx = await TestFixture.CreateAsync(sqliteConnectionString: connectionString);
        // WAL lets ApplyAsync's pre-transaction reads pass under the admin writer lock
        // (snapshot reads, one busy-waiting writer) so the candidate-touch signal below
        // is reached; rollback-journal SQLite would block the reads themselves.
        await fx.Db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;");
        var adminId = await SignInAdminAsync(fx);
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var job = await MatchTestData.CreateJobAsync(fx, company.Id, [], title: "Backend dev");
        var (candidate, resume) = await MatchTestData.CreateCandidateAsync(fx, "adminfirst@example.com", ("C#", 2));
        fx.Db.ChangeTracker.Clear();

        // Admin first: real DeactivateAsync gated after the cascade touch-locks the job
        // row — company write and job lock held, decision still uncommitted.
        var adminGate = new GateAfterJobLockInterceptor();
        var companyOptions = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connectionString).AddInterceptors(adminGate).Options;
        await using var companyDb = new ApplicationDbContext(companyOptions);
        var companySvc = new CompanyAdminService(
            companyDb,
            new AdminAuditService(companyDb, fx.HttpContextAccessor, fx.AuthStateProvider),
            NullLogger<CompanyAdminService>.Instance,
            TimeProvider.System);
        var companyTask = Task.Run(() => companySvc.DeactivateAsync(company.Id, adminId, "Fraud reports."));
        await adminGate.Locked.Task.WaitAsync(TimeSpan.FromSeconds(30));

        // Real ApplyAsync on a second connection, synchronized at its transaction
        // start: EF SQLite begins IMMEDIATE, so BEGIN itself is the first lock
        // acquisition attempt and blocks on the admin locks before any touch UPDATE
        // executes. Not a timer and not its pre-transaction reads (already passed).
        var attempt = new SignalOnApplyTransactionStartingInterceptor();
        var touchExecuted = new CandidateTouchExecutedRecorder();
        var applyOptions = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connectionString).AddInterceptors(attempt, touchExecuted).Options;
        await using var applyDb = new ApplicationDbContext(applyOptions);
        var applySvc = new ApplicationService(applyDb, TimeProvider.System, NullLogger<ApplicationService>.Instance);
        var applyTask = Task.Run(() => applySvc.ApplyAsync(candidate.UserId, job.Id, resume.Id, null));
        await attempt.Attempted.Task.WaitAsync(TimeSpan.FromSeconds(30));
        adminGate.Release.TrySetResult();

        var companyResult = await companyTask.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(companyResult.Success, string.Join("; ", companyResult.Errors));
        var applyResult = await applyTask.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.False(applyResult.Success);
        Assert.Equal(ServiceErrorType.Conflict, applyResult.ErrorType);
        Assert.Contains("not accepting applications", string.Join("; ", applyResult.Errors));
        Assert.True(touchExecuted.Executed, "Apply never reached its candidate touch lock; the failure did not come from the post-lock recheck.");

        fx.Db.ChangeTracker.Clear();
        Assert.False(await fx.Db.Applications.AnyAsync(application => application.JobPostingId == job.Id));
        Assert.False((await fx.Db.CompanyProfiles.AsNoTracking().SingleAsync(c => c.Id == company.Id)).IsActive);

        await fx.DisposeAsync();
        try { File.Delete(dbPath); } catch (IOException) { }
    }

    private sealed class SignalOnApplyTransactionStartingInterceptor : DbTransactionInterceptor
    {
        public TaskCompletionSource Attempted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ValueTask<InterceptionResult<System.Data.Common.DbTransaction>> TransactionStartingAsync(
            System.Data.Common.DbConnection connection,
            TransactionStartingEventData eventData,
            InterceptionResult<System.Data.Common.DbTransaction> result,
            CancellationToken cancellationToken = default)
        {
            Attempted.TrySetResult();
            return ValueTask.FromResult(result);
        }
    }

    private sealed class CandidateTouchExecutedRecorder : DbCommandInterceptor
    {
        public bool Executed { get; private set; }

        public override ValueTask<int> NonQueryExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            int result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("Candidates", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains("FullName", StringComparison.OrdinalIgnoreCase))
            {
                Executed = true;
            }
            return ValueTask.FromResult(result);
        }
    }

    private sealed class GateAfterJobLockInterceptor : DbCommandInterceptor
    {
        public TaskCompletionSource Locked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int done;

        public override async ValueTask<int> NonQueryExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            int result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("JobPostings", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains("ExpiryDate", StringComparison.OrdinalIgnoreCase)
                && Interlocked.Exchange(ref done, 1) == 0)
            {
                Locked.TrySetResult();
                await Release.Task;
            }
            return result;
        }
    }
}
