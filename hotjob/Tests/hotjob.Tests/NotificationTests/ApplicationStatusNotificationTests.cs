using System.Data.Common;
using hotjob.Data;
using hotjob.DTOs.Employer;
using hotjob.Models;
using hotjob.Models.Application;
using hotjob.Models.Job;
using hotjob.Models.Resume;
using hotjob.Models.Users;
using hotjob.Repositories.Employer;
using hotjob.Repositories.Job;
using hotjob.Services.Billing;
using hotjob.Services.Common;
using hotjob.Services.Employer;
using hotjob.Services.Job;
using hotjob.Services.Notifications;
using hotjob.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace hotjob.Tests.NotificationTests;

/// <summary>
/// ATS status and job-close events: compare-and-swap under races, one transaction
/// per transition, active-recipient filtering and post-commit realtime pushes.
/// </summary>
public sealed class ApplicationStatusNotificationTests
{
    private static readonly DateTimeOffset Clock = new(2026, 11, 29, 9, 0, 0, TimeSpan.Zero);

    private static string NamedConnection() =>
        $"Data Source=ats-status-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";

    private static ApplicantService Applicants(
        TestFixture fx, TimeProvider clock, INotificationBroadcaster broadcaster) =>
        new(new ApplicantRepository(fx.Db), NullLogger<ApplicantService>.Instance, clock, broadcaster);

    private static JobService Jobs(
        TestFixture fx, TimeProvider clock, INotificationBroadcaster? broadcaster = null) =>
        new(
            fx.Db,
            new JobPostingRepository(fx.Db),
            new EntitlementService(fx.Db, TimeProvider.System),
            new StubJobAlertService(),
            NullLogger<JobService>.Instance,
            clock,
            broadcaster);

    private static async Task<CompanyProfile> SeedCompanyAsync(TestFixture fx)
    {
        var company = new CompanyProfile { CompanyName = "Status Co", Status = CompanyStatus.Approved };
        fx.Db.CompanyProfiles.Add(company);
        await fx.Db.SaveChangesAsync();
        return company;
    }

    private static async Task<string> SeedEmployerAsync(TestFixture fx, int companyId)
    {
        var user = await fx.SeedUserAsync($"hr-{Guid.NewGuid():N}@example.com", "Str0ng!Pass1", AppRoles.Employer);
        fx.Db.Employers.Add(new Employer
        {
            UserId = user.Id,
            CompanyProfileId = companyId,
            FullName = "HR",
            MembershipStatus = MembershipStatus.Active,
            IsOwner = true
        });
        await fx.Db.SaveChangesAsync();
        return user.Id;
    }

    private static async Task<JobPosting> SeedJobAsync(
        TestFixture fx, int companyId, string title = "Backend Engineer")
    {
        var job = new JobPosting
        {
            CompanyProfileId = companyId,
            Title = title,
            Description = "Build APIs.",
            Status = JobStatus.Published
        };
        fx.Db.JobPostings.Add(job);
        await fx.Db.SaveChangesAsync();
        return job;
    }

    private static async Task<(string UserId, int CandidateId)> SeedCandidateAsync(
        TestFixture fx, string name = "Candidate", bool active = true)
    {
        var user = await fx.SeedUserAsync(
            $"candidate-{Guid.NewGuid():N}@example.com", "Str0ng!Pass1", AppRoles.Candidate);
        if (!active)
        {
            user.IsActive = false;
            await fx.UserManager.UpdateAsync(user);
        }
        var candidate = new Candidate { UserId = user.Id, FullName = name };
        fx.Db.Candidates.Add(candidate);
        await fx.Db.SaveChangesAsync();
        return (user.Id, candidate.Id);
    }

    private static async Task<int> SeedResumeAsync(TestFixture fx, int candidateId, string title = "CV")
    {
        var resume = new Resume { CandidateId = candidateId, Title = title, IsPrimary = true };
        fx.Db.Resumes.Add(resume);
        await fx.Db.SaveChangesAsync();
        return resume.Id;
    }

    private static async Task<int> SeedApplicationAsync(
        TestFixture fx,
        int jobId,
        int resumeId,
        int candidateId,
        ApplicationStatus status = ApplicationStatus.Pending)
    {
        var application = new Application
        {
            JobPostingId = jobId,
            ResumeId = resumeId,
            CandidateId = candidateId,
            CurrentStatus = status,
            AppliedAt = Clock.UtcDateTime
        };
        fx.Db.Applications.Add(application);
        await fx.Db.SaveChangesAsync();
        return application.Id;
    }

    private static void Detach(TestFixture fx)
    {
        foreach (var entry in fx.Db.ChangeTracker.Entries().ToArray())
            entry.State = EntityState.Detached;
    }

    private static async Task<int> SeedInterviewAsync(
        TestFixture fx,
        int applicationId,
        InterviewStatus status,
        long revision)
    {
        var interview = new Interview
        {
            ApplicationId = applicationId,
            Round = 1,
            InterviewDate = Clock.UtcDateTime.AddDays(1),
            InterviewType = InterviewType.Online,
            Status = status,
            Revision = revision
        };
        fx.Db.Interviews.Add(interview);
        await fx.Db.SaveChangesAsync();
        return interview.Id;
    }

    [Theory]
    [InlineData(ApplicationStatus.Pending, ApplicationStatus.Viewed)]
    [InlineData(ApplicationStatus.Viewed, ApplicationStatus.Shortlisted)]
    [InlineData(ApplicationStatus.Shortlisted, ApplicationStatus.Interviewing)]
    [InlineData(ApplicationStatus.Interviewing, ApplicationStatus.Offered)]
    [InlineData(ApplicationStatus.Pending, ApplicationStatus.Rejected)]
    [InlineData(ApplicationStatus.Viewed, ApplicationStatus.Rejected)]
    [InlineData(ApplicationStatus.Shortlisted, ApplicationStatus.Rejected)]
    [InlineData(ApplicationStatus.Interviewing, ApplicationStatus.Rejected)]
    public async Task EveryAllowedStatusTransition_NotifiesOnce(
        ApplicationStatus from, ApplicationStatus to)
    {
        await using var fx = await TestFixture.CreateAsync(sqliteConnectionString: NamedConnection());
        var company = await SeedCompanyAsync(fx);
        var owner = await SeedEmployerAsync(fx, company.Id);
        var job = await SeedJobAsync(fx, company.Id);
        var (candidateUserId, candidateId) = await SeedCandidateAsync(fx);
        var resumeId = await SeedResumeAsync(fx, candidateId);
        var appId = await SeedApplicationAsync(fx, job.Id, resumeId, candidateId, from);
        Detach(fx);
        var clock = new FakeTimeProvider(Clock);
        var push = new RecordingBroadcaster();

        var result = await Applicants(fx, clock, push).UpdateStatusAsync(
            owner, appId, new UpdateStatusRequest { Status = to, Notes = "  reviewed  " });

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal(to, result.Data!.CurrentStatus);
        var history = Assert.Single(fx.Db.ApplicationStatusHistories.AsNoTracking());
        Assert.Equal(appId, history.ApplicationId);
        Assert.Equal(to, history.Status);
        Assert.Equal("reviewed", history.Notes);
        Assert.Equal(Clock.UtcDateTime, history.ChangedAt);
        var note = Assert.Single(fx.Db.Notifications.AsNoTracking());
        Assert.Equal(candidateUserId, note.UserId);
        Assert.Equal(NotificationKinds.ApplicationStatusChanged, note.Kind);
        Assert.Equal(job.Id, note.RelatedJobPostingId);
        Assert.Equal(Clock.UtcDateTime, note.CreatedAt);
        Assert.False(note.IsRead);
        Assert.InRange(note.Title.Length, 1, 200);
        Assert.InRange(note.Content!.Length, 1, 2000);
        Assert.Equal(new[] { candidateUserId }, push.UserIds);
    }

    [Fact]
    public async Task SameOrInvalidStatus_DoesNotNotify()
    {
        await using var fx = await TestFixture.CreateAsync(sqliteConnectionString: NamedConnection());
        var company = await SeedCompanyAsync(fx);
        var owner = await SeedEmployerAsync(fx, company.Id);
        var job = await SeedJobAsync(fx, company.Id);
        var (_, candidateId) = await SeedCandidateAsync(fx);
        var resumeId = await SeedResumeAsync(fx, candidateId);
        var appId = await SeedApplicationAsync(fx, job.Id, resumeId, candidateId, ApplicationStatus.Viewed);
        Detach(fx);
        var push = new RecordingBroadcaster();
        var service = Applicants(fx, new FakeTimeProvider(Clock), push);

        var same = await service.UpdateStatusAsync(owner, appId,
            new UpdateStatusRequest { Status = ApplicationStatus.Viewed });
        var backward = await service.UpdateStatusAsync(owner, appId,
            new UpdateStatusRequest { Status = ApplicationStatus.Pending });
        var withdraw = await service.UpdateStatusAsync(owner, appId,
            new UpdateStatusRequest { Status = ApplicationStatus.Withdrawn });
        var terminal = await service.UpdateStatusAsync(owner, appId,
            new UpdateStatusRequest { Status = ApplicationStatus.Offered });

        Assert.True(same.Success, string.Join("; ", same.Errors));
        Assert.Equal(ServiceErrorType.Conflict, backward.ErrorType);
        Assert.Equal(ServiceErrorType.Validation, withdraw.ErrorType);
        Assert.Equal(ServiceErrorType.Conflict, terminal.ErrorType);
        Assert.Equal(ApplicationStatus.Viewed,
            await fx.Db.Applications.AsNoTracking()
                .Where(application => application.Id == appId)
                .Select(application => application.CurrentStatus)
                .SingleAsync());
        Assert.Empty(fx.Db.ApplicationStatusHistories.AsNoTracking());
        Assert.Empty(fx.Db.Notifications.AsNoTracking());
        Assert.Empty(push.UserIds);
    }

    [Fact]
    public async Task StaleExpectedStatus_ReturnsConflictWithoutHistoryOrPush()
    {
        var connectionString = NamedConnection();
        await using var fx = await TestFixture.CreateAsync(sqliteConnectionString: connectionString);
        var company = await SeedCompanyAsync(fx);
        var owner = await SeedEmployerAsync(fx, company.Id);
        var job = await SeedJobAsync(fx, company.Id);
        var (candidateUserId, candidateId) = await SeedCandidateAsync(fx);
        var (_, racingCandidateId) = await SeedCandidateAsync(fx, "Racing candidate");
        var resumeId = await SeedResumeAsync(fx, candidateId);
        var staleId = await SeedApplicationAsync(fx, job.Id, resumeId, candidateId);
        var racingId = await SeedApplicationAsync(fx, job.Id,
            await SeedResumeAsync(fx, racingCandidateId), racingCandidateId);
        Detach(fx);

        // The losing predicate never matches: another writer already moved the row.
        var repo = new ApplicantRepository(fx.Db);
        Assert.Equal(0, (await repo.TryUpdateApplicationStatusAsync(
            company.Id, staleId, ApplicationStatus.Interviewing, ApplicationStatus.Viewed)).Affected);
        Assert.Equal(0, (await repo.TryUpdateApplicationStatusAsync(
            company.Id + 1, staleId, ApplicationStatus.Pending, ApplicationStatus.Viewed)).Affected);
        Assert.Equal(ApplicationStatus.Pending,
            await fx.Db.Applications.AsNoTracking()
                .Where(application => application.Id == staleId)
                .Select(application => application.CurrentStatus)
                .SingleAsync());

        // A real second connection lands the competing status after selection, before CAS.
        var race = new WriteAfterSelectionInterceptor(connectionString)
        {
            ApplicationId = racingId,
            Status = ApplicationStatus.Offered
        };
        await using var racingFx = await TestFixture.CreateAsync(
            services => services.AddDbContext<ApplicationDbContext>(options => options.AddInterceptors(race)),
            connectionString);
        var push = new RecordingBroadcaster();
        race.Arm();

        var result = await Applicants(racingFx, new FakeTimeProvider(Clock), push).UpdateStatusAsync(
            owner, racingId, new UpdateStatusRequest { Status = ApplicationStatus.Viewed });

        Assert.Equal(ServiceErrorType.Conflict, result.ErrorType);
        Assert.Equal(1, race.ExternalWrites);
        Assert.Equal(ApplicationStatus.Offered,
            await racingFx.Db.Applications.AsNoTracking()
                .Where(application => application.Id == racingId)
                .Select(application => application.CurrentStatus)
                .SingleAsync());
        Assert.Empty(racingFx.Db.ApplicationStatusHistories.AsNoTracking());
        Assert.Empty(racingFx.Db.Notifications.AsNoTracking());
        Assert.Empty(push.UserIds);
    }

    [Fact]
    public async Task TryLockOwnedApplication_AppliedAtFractionalTicks_MatchAndMismatch()
    {
        await using var fx = await TestFixture.CreateAsync(sqliteConnectionString: NamedConnection());
        var company = await SeedCompanyAsync(fx);
        var job = await SeedJobAsync(fx, company.Id);
        var (_, candidateId) = await SeedCandidateAsync(fx);
        var appId = await SeedApplicationAsync(fx, job.Id, await SeedResumeAsync(fx, candidateId), candidateId);
        // Fractional ticks beyond millisecond precision: the stored value
        // must round-trip exactly for the cycle-marker equality to hold.
        var fractional = Clock.UtcDateTime.AddTicks(1234567);
        await fx.Db.Applications
            .Where(application => application.Id == appId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(application => application.AppliedAt, fractional));
        Detach(fx);
        var repo = new ApplicantRepository(fx.Db);

        await using (var tx = await fx.Db.Database.BeginTransactionAsync())
        {
            Assert.True(await repo.TryLockOwnedApplicationAsync(
                company.Id, appId, ApplicationStatus.Pending,
                expectedAppliedAt: fractional));
            await tx.RollbackAsync();
        }

        await using (var tx = await fx.Db.Database.BeginTransactionAsync())
        {
            Assert.False(await repo.TryLockOwnedApplicationAsync(
                company.Id, appId, ApplicationStatus.Pending,
                expectedAppliedAt: fractional.AddTicks(1)));
            await tx.RollbackAsync();
        }
    }

    [Fact]
    public async Task CloseJob_RejectsOnlyOpenApplicationsAtomically()
    {
        await using var fx = await TestFixture.CreateAsync(sqliteConnectionString: NamedConnection());
        var company = await SeedCompanyAsync(fx);
        var owner = await SeedEmployerAsync(fx, company.Id);
        var job = await SeedJobAsync(fx, company.Id);
        var (pendingUser, pendingCandidate) = await SeedCandidateAsync(fx, "Pending");
        var (viewedUser, viewedCandidate) = await SeedCandidateAsync(fx, "Viewed");
        var (shortlistedUser, shortlistedCandidate) = await SeedCandidateAsync(fx, "Shortlisted");
        var (interviewingUser, interviewingCandidate) = await SeedCandidateAsync(fx, "Interviewing");
        var (offeredUser, offeredCandidate) = await SeedCandidateAsync(fx, "Offered");
        var (rejectedUser, rejectedCandidate) = await SeedCandidateAsync(fx, "Rejected");
        var (withdrawnUser, withdrawnCandidate) = await SeedCandidateAsync(fx, "Withdrawn");
        var resumeId = await SeedResumeAsync(fx, pendingCandidate);
        var pendingId = await SeedApplicationAsync(fx, job.Id, resumeId, pendingCandidate);
        var viewedId = await SeedApplicationAsync(fx, job.Id,
            await SeedResumeAsync(fx, viewedCandidate), viewedCandidate, ApplicationStatus.Viewed);
        var shortlistedId = await SeedApplicationAsync(fx, job.Id,
            await SeedResumeAsync(fx, shortlistedCandidate), shortlistedCandidate, ApplicationStatus.Shortlisted);
        var interviewingId = await SeedApplicationAsync(fx, job.Id,
            await SeedResumeAsync(fx, interviewingCandidate), interviewingCandidate, ApplicationStatus.Interviewing);
        var offeredId = await SeedApplicationAsync(fx, job.Id,
            await SeedResumeAsync(fx, offeredCandidate), offeredCandidate, ApplicationStatus.Offered);
        var rejectedId = await SeedApplicationAsync(fx, job.Id,
            await SeedResumeAsync(fx, rejectedCandidate), rejectedCandidate, ApplicationStatus.Rejected);
        var withdrawnId = await SeedApplicationAsync(fx, job.Id,
            await SeedResumeAsync(fx, withdrawnCandidate), withdrawnCandidate, ApplicationStatus.Withdrawn);
        Detach(fx);
        var clock = new FakeTimeProvider(Clock);
        var push = new RecordingBroadcaster();

        var closed = await Jobs(fx, clock, push).DeleteOrCloseAsync(owner, job.Id);

        Assert.True(closed.Success, string.Join("; ", closed.Errors));
        Assert.True(closed.Data!.Closed);
        Assert.Equal(JobStatus.Closed,
            await fx.Db.JobPostings.AsNoTracking().Where(row => row.Id == job.Id)
                .Select(row => row.Status).SingleAsync());
        foreach (var id in new[] { pendingId, viewedId, shortlistedId, interviewingId })
        {
            Assert.Equal(ApplicationStatus.Rejected,
                await fx.Db.Applications.AsNoTracking().Where(row => row.Id == id)
                    .Select(row => row.CurrentStatus).SingleAsync());
        }
        Assert.Equal(ApplicationStatus.Offered, await StatusOf(fx, offeredId));
        Assert.Equal(ApplicationStatus.Rejected, await StatusOf(fx, rejectedId));
        Assert.Equal(ApplicationStatus.Withdrawn, await StatusOf(fx, withdrawnId));

        var histories = await fx.Db.ApplicationStatusHistories.AsNoTracking().ToListAsync();
        Assert.Equal(4, histories.Count);
        Assert.All(histories, history =>
        {
            Assert.Equal(ApplicationStatus.Rejected, history.Status);
            Assert.Equal("Job closed", history.Notes);
            Assert.Equal(Clock.UtcDateTime, history.ChangedAt);
        });
        var notes = await fx.Db.Notifications.AsNoTracking().ToListAsync();
        Assert.Equal(4, notes.Count);
        Assert.All(notes, note =>
        {
            Assert.Equal(NotificationKinds.ApplicationStatusChanged, note.Kind);
            Assert.Equal(job.Id, note.RelatedJobPostingId);
            Assert.Equal("Application closed", note.Title);
            Assert.Contains("Job closed", note.Content);
            Assert.Equal(Clock.UtcDateTime, note.CreatedAt);
            Assert.True(note.Title.Length <= 200);
            Assert.True(note.Content!.Length <= 2000);
        });
        Assert.Equal(4, notes.Count(note => new[]
        {
            pendingUser, viewedUser, shortlistedUser, interviewingUser
        }.Contains(note.UserId, StringComparer.Ordinal)));
        Assert.Equal(4, push.UserIds.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(4, push.UserIds.Count);
        Assert.DoesNotContain(offeredUser, push.UserIds);
        Assert.DoesNotContain(rejectedUser, push.UserIds);
        Assert.DoesNotContain(withdrawnUser, push.UserIds);
    }

    [Fact]
    public async Task CloseJob_CancelsScheduledInterviewsOfRejectedApplicationsAndPreservesCompleted()
    {
        await using var fx = await TestFixture.CreateAsync(sqliteConnectionString: NamedConnection());
        var company = await SeedCompanyAsync(fx);
        var owner = await SeedEmployerAsync(fx, company.Id);
        var job = await SeedJobAsync(fx, company.Id);
        var (_, candidateId) = await SeedCandidateAsync(fx, "Interviewing");
        var appId = await SeedApplicationAsync(fx, job.Id,
            await SeedResumeAsync(fx, candidateId), candidateId, ApplicationStatus.Interviewing);
        var scheduledId = await SeedInterviewAsync(fx, appId, InterviewStatus.Scheduled, revision: 4);
        var completedId = await SeedInterviewAsync(fx, appId, InterviewStatus.Completed, revision: 2);
        Detach(fx);

        var closed = await Jobs(fx, new FakeTimeProvider(Clock)).DeleteOrCloseAsync(owner, job.Id);

        Assert.True(closed.Success, string.Join("; ", closed.Errors));
        Assert.Equal(ApplicationStatus.Rejected, await StatusOf(fx, appId));
        var interviews = await fx.Db.Interviews.AsNoTracking().ToDictionaryAsync(row => row.Id);
        Assert.Equal(InterviewStatus.Cancelled, interviews[scheduledId].Status);
        Assert.Equal(5L, interviews[scheduledId].Revision);
        Assert.Equal(InterviewStatus.Completed, interviews[completedId].Status);
        Assert.Equal(2L, interviews[completedId].Revision);
    }

    private static async Task<ApplicationStatus> StatusOf(TestFixture fx, int applicationId) =>
        await fx.Db.Applications.AsNoTracking().Where(row => row.Id == applicationId)
            .Select(row => row.CurrentStatus).SingleAsync();

    [Fact]
    public async Task CloseRacingOffer_RollsBackEntireClose()
    {
        var connectionString = NamedConnection();
        await using var fx = await TestFixture.CreateAsync(sqliteConnectionString: connectionString);
        var company = await SeedCompanyAsync(fx);
        var owner = await SeedEmployerAsync(fx, company.Id);
        var job = await SeedJobAsync(fx, company.Id);
        var (raceUser, raceCandidate) = await SeedCandidateAsync(fx, "Racing");
        var (otherUser, otherCandidate) = await SeedCandidateAsync(fx, "Other");
        var raceId = await SeedApplicationAsync(fx, job.Id,
            await SeedResumeAsync(fx, raceCandidate), raceCandidate);
        var otherId = await SeedApplicationAsync(fx, job.Id,
            await SeedResumeAsync(fx, otherCandidate), otherCandidate);
        Detach(fx);

        var race = new WriteAfterSelectionInterceptor(connectionString)
        {
            ApplicationId = raceId,
            Status = ApplicationStatus.Offered
        };
        await using var racingFx = await TestFixture.CreateAsync(
            services => services.AddDbContext<ApplicationDbContext>(options => options.AddInterceptors(race)),
            connectionString);
        var push = new RecordingBroadcaster();
        race.Arm();

        var closed = await Jobs(racingFx, new FakeTimeProvider(Clock), push).DeleteOrCloseAsync(owner, job.Id);

        Assert.Equal(ServiceErrorType.Conflict, closed.ErrorType);
        Assert.Equal(1, race.ExternalWrites);
        Assert.Equal(JobStatus.Published,
            await racingFx.Db.JobPostings.AsNoTracking().Where(row => row.Id == job.Id)
                .Select(row => row.Status).SingleAsync());
        Assert.Equal(ApplicationStatus.Offered, await StatusOf(racingFx, raceId));
        Assert.Equal(ApplicationStatus.Pending, await StatusOf(racingFx, otherId));
        Assert.Empty(racingFx.Db.ApplicationStatusHistories.AsNoTracking());
        Assert.Empty(racingFx.Db.Notifications.AsNoTracking());
        Assert.Empty(push.UserIds);
        Assert.NotEqual(raceUser, otherUser);
    }

    [Fact]
    public async Task LostStatusCas_RetryOnSameContextSucceeds()
    {
        var connectionString = NamedConnection();
        await using var fx = await TestFixture.CreateAsync(sqliteConnectionString: connectionString);
        var company = await SeedCompanyAsync(fx);
        var owner = await SeedEmployerAsync(fx, company.Id);
        var job = await SeedJobAsync(fx, company.Id);
        var (candidateUserId, candidateId) = await SeedCandidateAsync(fx);
        var appId = await SeedApplicationAsync(fx, job.Id, await SeedResumeAsync(fx, candidateId), candidateId);
        Detach(fx);

        var race = new WriteAfterSelectionInterceptor(connectionString)
        {
            ApplicationId = appId,
            Status = ApplicationStatus.Viewed
        };
        await using var racingFx = await TestFixture.CreateAsync(
            services => services.AddDbContext<ApplicationDbContext>(options => options.AddInterceptors(race)),
            connectionString);
        var push = new RecordingBroadcaster();
        var service = Applicants(racingFx, new FakeTimeProvider(Clock), push);
        race.Arm();

        var lost = await service.UpdateStatusAsync(owner, appId,
            new UpdateStatusRequest { Status = ApplicationStatus.Viewed });

        Assert.Equal(ServiceErrorType.Conflict, lost.ErrorType);
        Assert.Equal(1, race.ExternalWrites);
        Assert.Empty(racingFx.Db.ApplicationStatusHistories.AsNoTracking());
        Assert.Empty(racingFx.Db.Notifications.AsNoTracking());
        Assert.Empty(push.UserIds);

        // No Detach between calls: the same scoped context must read the winner.
        var retry = await service.UpdateStatusAsync(owner, appId,
            new UpdateStatusRequest { Status = ApplicationStatus.Shortlisted });

        Assert.True(retry.Success, string.Join("; ", retry.Errors));
        Assert.Equal(ApplicationStatus.Shortlisted, retry.Data!.CurrentStatus);
        Assert.Equal(ApplicationStatus.Shortlisted, await StatusOf(racingFx, appId));
        Assert.Single(racingFx.Db.ApplicationStatusHistories.AsNoTracking());
        var note = Assert.Single(racingFx.Db.Notifications.AsNoTracking());
        Assert.Equal(candidateUserId, note.UserId);
        Assert.Equal(NotificationKinds.ApplicationStatusChanged, note.Kind);
        Assert.Equal(new[] { candidateUserId }, push.UserIds);
    }

    [Fact]
    public async Task LostJobCloseCas_RetryOnSameContextSucceeds()
    {
        var connectionString = NamedConnection();
        await using var fx = await TestFixture.CreateAsync(sqliteConnectionString: connectionString);
        var company = await SeedCompanyAsync(fx);
        var owner = await SeedEmployerAsync(fx, company.Id);
        var job = await SeedJobAsync(fx, company.Id);
        var (candidateUserId, candidateId) = await SeedCandidateAsync(fx);
        var appId = await SeedApplicationAsync(fx, job.Id, await SeedResumeAsync(fx, candidateId), candidateId);
        Detach(fx);

        var race = new WriteAfterSelectionInterceptor(connectionString)
        {
            JobId = job.Id,
            JobTargetStatus = JobStatus.Closed
        };
        await using var racingFx = await TestFixture.CreateAsync(
            services => services.AddDbContext<ApplicationDbContext>(options => options.AddInterceptors(race)),
            connectionString);
        var push = new RecordingBroadcaster();
        var service = Jobs(racingFx, new FakeTimeProvider(Clock), push);
        race.Arm();

        var lost = await service.DeleteOrCloseAsync(owner, job.Id);

        Assert.Equal(ServiceErrorType.Conflict, lost.ErrorType);
        Assert.Equal(1, race.ExternalWrites);
        Assert.Equal(JobStatus.Closed,
            await racingFx.Db.JobPostings.AsNoTracking().Where(row => row.Id == job.Id)
                .Select(row => row.Status).SingleAsync());
        Assert.Empty(racingFx.Db.ApplicationStatusHistories.AsNoTracking());
        Assert.Empty(racingFx.Db.Notifications.AsNoTracking());

        // Same context, no detached-by-test reset: the retry must read Closed.
        var retry = await service.DeleteOrCloseAsync(owner, job.Id);

        Assert.True(retry.Success, string.Join("; ", retry.Errors));
        Assert.Equal(JobStatus.Closed,
            await racingFx.Db.JobPostings.AsNoTracking().Where(row => row.Id == job.Id)
                .Select(row => row.Status).SingleAsync());
        Assert.Equal(ApplicationStatus.Rejected, await StatusOf(racingFx, appId));
        Assert.Single(racingFx.Db.ApplicationStatusHistories.AsNoTracking());
        var note = Assert.Single(racingFx.Db.Notifications.AsNoTracking());
        Assert.Equal(candidateUserId, note.UserId);
        Assert.Equal(new[] { candidateUserId }, push.UserIds);
    }

    [Fact]
    public async Task LostCloseApplicationCas_LeavesNoStaleApplicationForAts()
    {
        var connectionString = NamedConnection();
        await using var fx = await TestFixture.CreateAsync(sqliteConnectionString: connectionString);
        var company = await SeedCompanyAsync(fx);
        var owner = await SeedEmployerAsync(fx, company.Id);
        var job = await SeedJobAsync(fx, company.Id);
        var (candidateUserId, candidateId) = await SeedCandidateAsync(fx);
        var appId = await SeedApplicationAsync(fx, job.Id, await SeedResumeAsync(fx, candidateId), candidateId);
        Detach(fx);

        var race = new WriteAfterSelectionInterceptor(connectionString)
        {
            ApplicationId = appId,
            Status = ApplicationStatus.Viewed
        };
        await using var racingFx = await TestFixture.CreateAsync(
            services => services.AddDbContext<ApplicationDbContext>(options => options.AddInterceptors(race)),
            connectionString);
        var push = new RecordingBroadcaster();
        var jobs = Jobs(racingFx, new FakeTimeProvider(Clock), push);
        var applicants = Applicants(racingFx, new FakeTimeProvider(Clock), push);
        race.Arm();

        var lost = await jobs.DeleteOrCloseAsync(owner, job.Id);

        Assert.Equal(ServiceErrorType.Conflict, lost.ErrorType);
        Assert.Equal(1, race.ExternalWrites);
        Assert.Equal(JobStatus.Published,
            await racingFx.Db.JobPostings.AsNoTracking().Where(row => row.Id == job.Id)
                .Select(row => row.Status).SingleAsync());
        Assert.Equal(ApplicationStatus.Viewed, await StatusOf(racingFx, appId));
        Assert.Empty(racingFx.Db.ApplicationStatusHistories.AsNoTracking());

        var changed = await applicants.UpdateStatusAsync(owner, appId,
            new UpdateStatusRequest { Status = ApplicationStatus.Shortlisted });

        Assert.True(changed.Success, string.Join("; ", changed.Errors));
        Assert.Equal(ApplicationStatus.Shortlisted, await StatusOf(racingFx, appId));

        var closed = await jobs.DeleteOrCloseAsync(owner, job.Id);

        Assert.True(closed.Success, string.Join("; ", closed.Errors));
        Assert.Equal(JobStatus.Closed,
            await racingFx.Db.JobPostings.AsNoTracking().Where(row => row.Id == job.Id)
                .Select(row => row.Status).SingleAsync());
        Assert.Equal(ApplicationStatus.Rejected, await StatusOf(racingFx, appId));
        Assert.Equal(2, await racingFx.Db.ApplicationStatusHistories.AsNoTracking().CountAsync());
        Assert.Equal(2, await racingFx.Db.Notifications.AsNoTracking().CountAsync());
        Assert.Equal(2, push.UserIds.Count);
        Assert.All(racingFx.Db.Notifications.AsNoTracking(),
            note => Assert.Equal(candidateUserId, note.UserId));
    }

    [Fact]
    public async Task FailedStatusSave_DoesNotLeakAddedRowsIntoRetry()
    {
        var connectionString = NamedConnection();
        await using var fx = await TestFixture.CreateAsync(sqliteConnectionString: connectionString);
        var company = await SeedCompanyAsync(fx);
        var owner = await SeedEmployerAsync(fx, company.Id);
        var job = await SeedJobAsync(fx, company.Id);
        var (candidateUserId, candidateId) = await SeedCandidateAsync(fx);
        var appId = await SeedApplicationAsync(fx, job.Id, await SeedResumeAsync(fx, candidateId), candidateId);
        Detach(fx);
        var fail = new FailFirstStatusInsertInterceptor();
        await using var failingFx = await TestFixture.CreateAsync(
            services => services.AddDbContext<ApplicationDbContext>(options => options.AddInterceptors(fail)),
            connectionString);
        var push = new RecordingBroadcaster();
        var service = Applicants(failingFx, new FakeTimeProvider(Clock), push);
        fail.Arm();

        await Assert.ThrowsAsync<DbUpdateException>(() => service.UpdateStatusAsync(
            owner, appId, new UpdateStatusRequest { Status = ApplicationStatus.Viewed }));

        Assert.Empty(failingFx.Db.ApplicationStatusHistories.AsNoTracking());
        Assert.Empty(failingFx.Db.Notifications.AsNoTracking());

        var retry = await service.UpdateStatusAsync(owner, appId,
            new UpdateStatusRequest { Status = ApplicationStatus.Viewed });

        Assert.True(retry.Success, string.Join("; ", retry.Errors));
        Assert.Equal(ApplicationStatus.Viewed, retry.Data!.CurrentStatus);
        Assert.Single(failingFx.Db.ApplicationStatusHistories.AsNoTracking());
        var note = Assert.Single(failingFx.Db.Notifications.AsNoTracking());
        Assert.Equal(candidateUserId, note.UserId);
        Assert.Equal(NotificationKinds.ApplicationStatusChanged, note.Kind);
        Assert.Single(push.UserIds);
    }

    [Fact]
    public async Task RejectApplication_FailedSave_RollsBackStatusHistoryAndInterviewCancellation()
    {
        var connectionString = NamedConnection();
        await using var fx = await TestFixture.CreateAsync(sqliteConnectionString: connectionString);
        var company = await SeedCompanyAsync(fx);
        var owner = await SeedEmployerAsync(fx, company.Id);
        var job = await SeedJobAsync(fx, company.Id);
        var (candidateUserId, candidateId) = await SeedCandidateAsync(fx);
        var appId = await SeedApplicationAsync(fx, job.Id,
            await SeedResumeAsync(fx, candidateId), candidateId, ApplicationStatus.Interviewing);
        var scheduledId = await SeedInterviewAsync(fx, appId, InterviewStatus.Scheduled, revision: 4);
        var completedId = await SeedInterviewAsync(fx, appId, InterviewStatus.Completed, revision: 2);
        Detach(fx);

        var fail = new FailFirstStatusInsertInterceptor();
        await using var failingFx = await TestFixture.CreateAsync(
            services => services.AddDbContext<ApplicationDbContext>(options => options.AddInterceptors(fail)),
            connectionString);
        var push = new RecordingBroadcaster();
        var service = Applicants(failingFx, new FakeTimeProvider(Clock), push);
        fail.Arm();

        await Assert.ThrowsAsync<DbUpdateException>(() => service.UpdateStatusAsync(
            owner, appId, new UpdateStatusRequest { Status = ApplicationStatus.Rejected, Notes = "Not a fit" }));

        // The whole rejection rolled back: status, interview, history, notification.
        Assert.Equal(ApplicationStatus.Interviewing, await StatusOf(failingFx, appId));
        var rolledBack = await failingFx.Db.Interviews.AsNoTracking().ToDictionaryAsync(row => row.Id);
        Assert.Equal((InterviewStatus.Scheduled, 4L), (rolledBack[scheduledId].Status, rolledBack[scheduledId].Revision));
        Assert.Equal((InterviewStatus.Completed, 2L), (rolledBack[completedId].Status, rolledBack[completedId].Revision));
        Assert.Empty(failingFx.Db.ApplicationStatusHistories.AsNoTracking());
        Assert.Empty(failingFx.Db.Notifications.AsNoTracking());
        Assert.Empty(push.UserIds);

        // Same-context retry re-reads the persisted rows and applies all of it once.
        var retry = await service.UpdateStatusAsync(
            owner, appId, new UpdateStatusRequest { Status = ApplicationStatus.Rejected, Notes = "Not a fit" });

        Assert.True(retry.Success, string.Join("; ", retry.Errors));
        Assert.Equal(ApplicationStatus.Rejected, await StatusOf(failingFx, appId));
        var applied = await failingFx.Db.Interviews.AsNoTracking().ToDictionaryAsync(row => row.Id);
        Assert.Equal((InterviewStatus.Cancelled, 5L), (applied[scheduledId].Status, applied[scheduledId].Revision));
        Assert.Equal((InterviewStatus.Completed, 2L), (applied[completedId].Status, applied[completedId].Revision));
        var history = Assert.Single(failingFx.Db.ApplicationStatusHistories.AsNoTracking());
        Assert.Equal(ApplicationStatus.Rejected, history.Status);
        var note = Assert.Single(failingFx.Db.Notifications.AsNoTracking());
        Assert.Equal(candidateUserId, note.UserId);
        Assert.Equal(NotificationKinds.ApplicationStatusChanged, note.Kind);
        Assert.Single(push.UserIds);
    }

    [Fact]
    public async Task RejectApplication_FailedSave_RestoresTrackedModifiedApplicationAndInterview()
    {
        var connectionString = NamedConnection();
        await using var fx = await TestFixture.CreateAsync(sqliteConnectionString: connectionString);
        var company = await SeedCompanyAsync(fx);
        var owner = await SeedEmployerAsync(fx, company.Id);
        var job = await SeedJobAsync(fx, company.Id);
        var (candidateUserId, candidateId) = await SeedCandidateAsync(fx);
        var appId = await SeedApplicationAsync(fx, job.Id,
            await SeedResumeAsync(fx, candidateId), candidateId, ApplicationStatus.Interviewing);
        var scheduledId = await SeedInterviewAsync(fx, appId, InterviewStatus.Scheduled, revision: 4);
        Detach(fx);

        var fail = new FailFirstStatusInsertInterceptor();
        await using var failingFx = await TestFixture.CreateAsync(
            services => services.AddDbContext<ApplicationDbContext>(options => options.AddInterceptors(fail)),
            connectionString);

        // Pending (unsaved) edits on this same context/kernel: the rejection's
        // CAS + interview-cancellation syncs must roll the tracker back to
        // exactly these values when the save fails, pending edits preserved.
        var trackedApp = await failingFx.Db.Applications.SingleAsync(application => application.Id == appId);
        trackedApp.CoverLetter = "pending cover letter";
        Assert.Equal(EntityState.Modified, failingFx.Db.Entry(trackedApp).State);
        var trackedInterview = await failingFx.Db.Interviews.SingleAsync(interview => interview.Id == scheduledId);
        trackedInterview.Notes = "pending note";
        Assert.Equal(EntityState.Modified, failingFx.Db.Entry(trackedInterview).State);

        var push = new RecordingBroadcaster();
        var service = Applicants(failingFx, new FakeTimeProvider(Clock), push);
        fail.Arm();

        await Assert.ThrowsAsync<DbUpdateException>(() => service.UpdateStatusAsync(
            owner, appId, new UpdateStatusRequest { Status = ApplicationStatus.Rejected, Notes = "Not a fit" }));

        // Database rolled back completely (including the pending edits' writes).
        Assert.Equal(ApplicationStatus.Interviewing, await StatusOf(failingFx, appId));
        var rolledBackApp = await failingFx.Db.Applications.AsNoTracking().SingleAsync(application => application.Id == appId);
        Assert.Null(rolledBackApp.CoverLetter);
        var rolledBackInterview = await failingFx.Db.Interviews.AsNoTracking().SingleAsync(interview => interview.Id == scheduledId);
        Assert.Equal((InterviewStatus.Scheduled, 4L, (string?)null),
            (rolledBackInterview.Status, rolledBackInterview.Revision, rolledBackInterview.Notes));
        Assert.Empty(failingFx.Db.ApplicationStatusHistories.AsNoTracking());
        Assert.Empty(failingFx.Db.Notifications.AsNoTracking());
        Assert.Empty(push.UserIds);

        // Tracker restored to the pre-CAS state: pending edits intact, synced
        // properties back to their database values (not stuck at Rejected/
        // Cancelled as if the rolled-back transaction had committed).
        Assert.Equal(ApplicationStatus.Interviewing, trackedApp.CurrentStatus);
        Assert.Equal(ApplicationStatus.Interviewing,
            (ApplicationStatus)failingFx.Db.Entry(trackedApp).Property(application => application.CurrentStatus).OriginalValue!);
        Assert.Equal(EntityState.Modified, failingFx.Db.Entry(trackedApp).State);
        Assert.Equal("pending cover letter", trackedApp.CoverLetter);
        Assert.Equal(InterviewStatus.Scheduled, trackedInterview.Status);
        Assert.Equal(4L, trackedInterview.Revision);
        Assert.Equal(InterviewStatus.Scheduled,
            (InterviewStatus)failingFx.Db.Entry(trackedInterview).Property(interview => interview.Status).OriginalValue!);
        Assert.Equal(4L,
            (long)failingFx.Db.Entry(trackedInterview).Property(interview => interview.Revision).OriginalValue!);
        Assert.Equal(EntityState.Modified, failingFx.Db.Entry(trackedInterview).State);
        Assert.Equal("pending note", trackedInterview.Notes);

        // Same-context retry applies the rejection for real (not a silent
        // same-status no-op against the still-open database row) and flushes
        // the preserved pending edits.
        var retry = await service.UpdateStatusAsync(
            owner, appId, new UpdateStatusRequest { Status = ApplicationStatus.Rejected, Notes = "Not a fit" });

        Assert.True(retry.Success, string.Join("; ", retry.Errors));
        Assert.Equal(ApplicationStatus.Rejected, retry.Data!.CurrentStatus);
        var appliedApp = await failingFx.Db.Applications.AsNoTracking().SingleAsync(application => application.Id == appId);
        Assert.Equal(ApplicationStatus.Rejected, appliedApp.CurrentStatus);
        Assert.Equal("pending cover letter", appliedApp.CoverLetter);
        var appliedInterview = await failingFx.Db.Interviews.AsNoTracking().SingleAsync(interview => interview.Id == scheduledId);
        Assert.Equal((InterviewStatus.Cancelled, 5L, "pending note"),
            (appliedInterview.Status, appliedInterview.Revision, appliedInterview.Notes));
        var history = Assert.Single(failingFx.Db.ApplicationStatusHistories.AsNoTracking());
        Assert.Equal(ApplicationStatus.Rejected, history.Status);
        var note = Assert.Single(failingFx.Db.Notifications.AsNoTracking());
        Assert.Equal(candidateUserId, note.UserId);
        Assert.Equal(NotificationKinds.ApplicationStatusChanged, note.Kind);
        Assert.Single(push.UserIds);
    }

    [Fact]
    public async Task FailedClose_DoesNotDetachUnrelatedAddedRows()
    {
        var connectionString = NamedConnection();
        await using var fx = await TestFixture.CreateAsync(sqliteConnectionString: connectionString);
        var company = await SeedCompanyAsync(fx);
        var owner = await SeedEmployerAsync(fx, company.Id);
        var job = await SeedJobAsync(fx, company.Id);
        var (candidateUserId, candidateId) = await SeedCandidateAsync(fx);
        var appId = await SeedApplicationAsync(fx, job.Id, await SeedResumeAsync(fx, candidateId), candidateId);
        Detach(fx);

        var race = new WriteAfterSelectionInterceptor(connectionString)
        {
            ApplicationId = appId,
            Status = ApplicationStatus.Viewed
        };
        await using var racingFx = await TestFixture.CreateAsync(
            services => services.AddDbContext<ApplicationDbContext>(options => options.AddInterceptors(race)),
            connectionString);
        var unrelatedHistory = new ApplicationStatusHistory
        {
            ApplicationId = appId,
            Status = ApplicationStatus.Pending,
            ChangedByUserId = owner,
            Notes = "Unrelated",
            ChangedAt = Clock.UtcDateTime
        };
        var unrelatedNote = new Notification
        {
            UserId = candidateUserId,
            Title = "Unrelated",
            CreatedAt = Clock.UtcDateTime
        };
        racingFx.Db.ApplicationStatusHistories.Add(unrelatedHistory);
        racingFx.Db.Notifications.Add(unrelatedNote);
        Assert.Equal(EntityState.Added, racingFx.Db.Entry(unrelatedHistory).State);
        Assert.Equal(EntityState.Added, racingFx.Db.Entry(unrelatedNote).State);

        var service = Jobs(racingFx, new FakeTimeProvider(Clock), new RecordingBroadcaster());
        race.Arm();
        var lost = await service.DeleteOrCloseAsync(owner, job.Id);

        Assert.Equal(ServiceErrorType.Conflict, lost.ErrorType);
        Assert.Equal(1, race.ExternalWrites);
        Assert.Equal(EntityState.Added, racingFx.Db.Entry(unrelatedHistory).State);
        Assert.Equal(EntityState.Added, racingFx.Db.Entry(unrelatedNote).State);

        await racingFx.Db.SaveChangesAsync();
        Assert.Single(racingFx.Db.ApplicationStatusHistories.AsNoTracking());
        Assert.Single(racingFx.Db.Notifications.AsNoTracking());

        var retry = await service.DeleteOrCloseAsync(owner, job.Id);

        Assert.True(retry.Success, string.Join("; ", retry.Errors));
        Assert.Equal(ApplicationStatus.Rejected, await StatusOf(racingFx, appId));
        Assert.Equal(2, await racingFx.Db.ApplicationStatusHistories.AsNoTracking().CountAsync());
        Assert.Equal(2, await racingFx.Db.Notifications.AsNoTracking().CountAsync());
    }

    [Fact]
    public async Task CancelledStatusSave_DoesNotLeaveAddedRowsTracked()
    {
        var connectionString = NamedConnection();
        using var cancel = new CancellationTokenSource();
        var fail = new FailFirstStatusInsertInterceptor(cancel);
        await using var fx = await TestFixture.CreateAsync(sqliteConnectionString: connectionString);
        var company = await SeedCompanyAsync(fx);
        var owner = await SeedEmployerAsync(fx, company.Id);
        var job = await SeedJobAsync(fx, company.Id);
        var (_, candidateId) = await SeedCandidateAsync(fx);
        var appId = await SeedApplicationAsync(fx, job.Id, await SeedResumeAsync(fx, candidateId), candidateId);
        Detach(fx);
        await using var cancelFx = await TestFixture.CreateAsync(
            services => services.AddDbContext<ApplicationDbContext>(options => options.AddInterceptors(fail)),
            connectionString);
        var service = Applicants(cancelFx, new FakeTimeProvider(Clock), new RecordingBroadcaster());
        fail.Arm();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.UpdateStatusAsync(
            owner, appId, new UpdateStatusRequest { Status = ApplicationStatus.Viewed }, cancel.Token));

        Assert.DoesNotContain(cancelFx.Db.ChangeTracker.Entries<ApplicationStatusHistory>(),
            entry => entry.State == EntityState.Added);
        Assert.DoesNotContain(cancelFx.Db.ChangeTracker.Entries<Notification>(),
            entry => entry.State == EntityState.Added);
        Assert.Empty(cancelFx.Db.ApplicationStatusHistories.AsNoTracking());
        Assert.Empty(cancelFx.Db.Notifications.AsNoTracking());
        Assert.Equal(ApplicationStatus.Pending, await StatusOf(cancelFx, appId));
    }

    [Fact]
    public async Task CancelledClose_DoesNotLeaveAddedRowsTracked()
    {
        var connectionString = NamedConnection();
        using var cancel = new CancellationTokenSource();
        var fail = new FailFirstStatusInsertInterceptor(cancel);
        await using var fx = await TestFixture.CreateAsync(sqliteConnectionString: connectionString);
        var company = await SeedCompanyAsync(fx);
        var owner = await SeedEmployerAsync(fx, company.Id);
        var job = await SeedJobAsync(fx, company.Id);
        var (candidateUserId, candidateId) = await SeedCandidateAsync(fx);
        var appId = await SeedApplicationAsync(fx, job.Id, await SeedResumeAsync(fx, candidateId), candidateId);
        Detach(fx);
        await using var cancelFx = await TestFixture.CreateAsync(
            services => services.AddDbContext<ApplicationDbContext>(options => options.AddInterceptors(fail)),
            connectionString);
        var service = Jobs(cancelFx, new FakeTimeProvider(Clock), new RecordingBroadcaster());
        fail.Arm();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.DeleteOrCloseAsync(owner, job.Id, cancel.Token));

        Assert.DoesNotContain(cancelFx.Db.ChangeTracker.Entries<ApplicationStatusHistory>(),
            entry => entry.State == EntityState.Added);
        Assert.DoesNotContain(cancelFx.Db.ChangeTracker.Entries<Notification>(),
            entry => entry.State == EntityState.Added);
        Assert.Empty(cancelFx.Db.ApplicationStatusHistories.AsNoTracking());
        Assert.Empty(cancelFx.Db.Notifications.AsNoTracking());
        Assert.Equal(JobStatus.Published,
            await cancelFx.Db.JobPostings.AsNoTracking().Where(row => row.Id == job.Id)
                .Select(row => row.Status).SingleAsync());
        Assert.Equal(ApplicationStatus.Pending, await StatusOf(cancelFx, appId));

        var retry = await service.DeleteOrCloseAsync(owner, job.Id);

        Assert.True(retry.Success, string.Join("; ", retry.Errors));
        Assert.Single(cancelFx.Db.ApplicationStatusHistories.AsNoTracking());
        var note = Assert.Single(cancelFx.Db.Notifications.AsNoTracking());
        Assert.Equal(candidateUserId, note.UserId);
        Assert.Equal(ApplicationStatus.Rejected, await StatusOf(cancelFx, appId));
    }

    [Fact]
    public async Task Close_DetachesPreTrackedApplication()
    {
        await using var fx = await TestFixture.CreateAsync(sqliteConnectionString: NamedConnection());
        var company = await SeedCompanyAsync(fx);
        var owner = await SeedEmployerAsync(fx, company.Id);
        var job = await SeedJobAsync(fx, company.Id);
        var (_, candidateId) = await SeedCandidateAsync(fx);
        var appId = await SeedApplicationAsync(fx, job.Id, await SeedResumeAsync(fx, candidateId), candidateId);
        Detach(fx);
        // Real circuits leave this entry tracked via InterviewService.GetOwnedForUpdateAsync.
        var preTracked = Assert.Single(await fx.Db.Applications
            .Where(application => application.Id == appId)
            .ToListAsync());
        Assert.Equal(ApplicationStatus.Pending, preTracked.CurrentStatus);
        Assert.Contains(fx.Db.ChangeTracker.Entries<Application>(),
            entry => entry.Entity.Id == appId);

        var closed = await Jobs(fx, new FakeTimeProvider(Clock), new RecordingBroadcaster())
            .DeleteOrCloseAsync(owner, job.Id);

        Assert.True(closed.Success, string.Join("; ", closed.Errors));
        Assert.DoesNotContain(fx.Db.ChangeTracker.Entries<Application>(),
            entry => entry.Entity.Id == appId);
        Assert.Equal(ApplicationStatus.Rejected, await StatusOf(fx, appId));

        var followUp = await Applicants(fx, new FakeTimeProvider(Clock), new RecordingBroadcaster())
            .UpdateStatusAsync(owner, appId,
                new UpdateStatusRequest { Status = ApplicationStatus.Shortlisted });

        Assert.False(followUp.Success);
        Assert.Equal(ServiceErrorType.Conflict, followUp.ErrorType);
        Assert.Contains("Rejected", Assert.Single(followUp.Errors));
    }

    [Fact]
    public async Task DisabledCandidate_StatusChangeIsBlockedWithoutNotification()
    {
        await using var fx = await TestFixture.CreateAsync(sqliteConnectionString: NamedConnection());
        var company = await SeedCompanyAsync(fx);
        var owner = await SeedEmployerAsync(fx, company.Id);
        var job = await SeedJobAsync(fx, company.Id);
        var (_, candidateId) = await SeedCandidateAsync(fx, "Disabled", active: false);
        var appId = await SeedApplicationAsync(fx, job.Id, await SeedResumeAsync(fx, candidateId), candidateId);
        Detach(fx);
        var push = new RecordingBroadcaster();

        var result = await Applicants(fx, new FakeTimeProvider(Clock), push).UpdateStatusAsync(
            owner, appId, new UpdateStatusRequest { Status = ApplicationStatus.Viewed });

        Assert.False(result.Success);
        Assert.Equal(ServiceErrorType.Conflict, result.ErrorType);
        Assert.Equal("Candidate account is unavailable.", Assert.Single(result.Errors));
        Assert.Equal(ApplicationStatus.Pending, await StatusOf(fx, appId));
        Assert.Empty(fx.Db.ApplicationStatusHistories.AsNoTracking());
        Assert.Empty(fx.Db.Notifications.AsNoTracking());
        Assert.Empty(push.UserIds);
    }

    [Fact]
    public async Task DisabledCandidate_RejectCleanupStillWorksWithoutNotification()
    {
        await using var fx = await TestFixture.CreateAsync(sqliteConnectionString: NamedConnection());
        var company = await SeedCompanyAsync(fx);
        var owner = await SeedEmployerAsync(fx, company.Id);
        var job = await SeedJobAsync(fx, company.Id);
        var (_, candidateId) = await SeedCandidateAsync(fx, "Disabled", active: false);
        var appId = await SeedApplicationAsync(fx, job.Id, await SeedResumeAsync(fx, candidateId), candidateId,
            ApplicationStatus.Interviewing);
        var scheduledId = await SeedInterviewAsync(fx, appId, InterviewStatus.Scheduled, revision: 4);
        Detach(fx);
        var push = new RecordingBroadcaster();

        var result = await Applicants(fx, new FakeTimeProvider(Clock), push).UpdateStatusAsync(
            owner, appId, new UpdateStatusRequest { Status = ApplicationStatus.Rejected, Notes = "position closed" });

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal(ApplicationStatus.Rejected, result.Data!.CurrentStatus);
        var history = Assert.Single(fx.Db.ApplicationStatusHistories.AsNoTracking());
        Assert.Equal(ApplicationStatus.Rejected, history.Status);
        Assert.Equal("position closed", history.Notes);
        var interview = await fx.Db.Interviews.AsNoTracking().SingleAsync(row => row.Id == scheduledId);
        Assert.Equal(InterviewStatus.Cancelled, interview.Status);
        Assert.Equal(5L, interview.Revision);
        Assert.Empty(fx.Db.Notifications.AsNoTracking());
        Assert.Empty(push.UserIds);
    }

    [Fact]
    public async Task DeactivationAfterCheck_StatusAdvanceLosesUnderCas()
    {
        var connectionString = NamedConnection();
        await using var fx = await TestFixture.CreateAsync(sqliteConnectionString: connectionString);
        var company = await SeedCompanyAsync(fx);
        var owner = await SeedEmployerAsync(fx, company.Id);
        var job = await SeedJobAsync(fx, company.Id);
        var (candidateUserId, candidateId) = await SeedCandidateAsync(fx);
        var appId = await SeedApplicationAsync(fx, job.Id, await SeedResumeAsync(fx, candidateId), candidateId);
        Detach(fx);

        var race = new DeactivateCandidateAtTransactionStartInterceptor(connectionString)
        {
            UserId = candidateUserId
        };
        await using var racingFx = await TestFixture.CreateAsync(
            services => services.AddDbContext<ApplicationDbContext>(options => options.AddInterceptors(race)),
            connectionString);
        var push = new RecordingBroadcaster();
        race.Arm();

        var result = await Applicants(racingFx, new FakeTimeProvider(Clock), push).UpdateStatusAsync(
            owner, appId, new UpdateStatusRequest { Status = ApplicationStatus.Viewed });

        Assert.False(result.Success);
        Assert.Equal(ServiceErrorType.Conflict, result.ErrorType);
        Assert.Equal("Candidate account is unavailable.", Assert.Single(result.Errors));
        Assert.Equal(1, race.ExternalWrites);
        Assert.Equal(ApplicationStatus.Pending, await StatusOf(racingFx, appId));
        Assert.Empty(racingFx.Db.ApplicationStatusHistories.AsNoTracking());
        Assert.Empty(racingFx.Db.Notifications.AsNoTracking());
        Assert.Empty(push.UserIds);
    }

    [Fact]
    public async Task CommittedStatusAndClose_CancelledRealtimeStillSucceed()
    {
        await using var fx = await TestFixture.CreateAsync(sqliteConnectionString: NamedConnection());
        var company = await SeedCompanyAsync(fx);
        var owner = await SeedEmployerAsync(fx, company.Id);
        var job = await SeedJobAsync(fx, company.Id);
        var (_, candidateId) = await SeedCandidateAsync(fx);
        var appId = await SeedApplicationAsync(fx, job.Id, await SeedResumeAsync(fx, candidateId), candidateId);
        Detach(fx);
        var clock = new FakeTimeProvider(Clock);
        var broadcaster = new NotificationBroadcaster(
            new CancelingRealtime(), NullLogger<NotificationBroadcaster>.Instance);

        var changed = await Applicants(fx, clock, broadcaster).UpdateStatusAsync(
            owner, appId, new UpdateStatusRequest { Status = ApplicationStatus.Viewed });
        Assert.True(changed.Success, string.Join("; ", changed.Errors));
        var afterChange = await fx.Db.Notifications.AsNoTracking().CountAsync();

        var closed = await Jobs(fx, clock, broadcaster).DeleteOrCloseAsync(owner, job.Id);

        Assert.True(closed.Success, string.Join("; ", closed.Errors));
        Assert.Equal(ApplicationStatus.Rejected, await StatusOf(fx, appId));
        Assert.Equal(JobStatus.Closed,
            await fx.Db.JobPostings.AsNoTracking().Where(row => row.Id == job.Id)
                .Select(row => row.Status).SingleAsync());
        Assert.Equal(afterChange + 1, await fx.Db.Notifications.AsNoTracking().CountAsync());
        Assert.Equal(2, await fx.Db.ApplicationStatusHistories.AsNoTracking().CountAsync());
    }

    /// <summary>
    /// Test-only seam: fires once when the service opens its write transaction,
    /// i.e. after status selection but before either compare-and-swap. The second
    /// context uses a distinct connection over the named shared-cache database.
    /// </summary>
    /// <summary>Deactivates the candidate once, at transaction start (after the caller's pre-tx check).</summary>
    private sealed class DeactivateCandidateAtTransactionStartInterceptor(string connectionString) : DbTransactionInterceptor
    {
        private int armed;

        public string UserId { get; init; } = string.Empty;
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
                ExternalWrites += await db.Users
                    .Where(user => user.Id == UserId)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(user => user.IsActive, false),
                        cancellationToken);
            }

            return result;
        }
    }

    private sealed class WriteAfterSelectionInterceptor(string connectionString) : DbTransactionInterceptor
    {
        private int armed;

        public int ApplicationId { get; init; }
        public ApplicationStatus Status { get; init; }
        public int JobId { get; init; }
        public JobStatus? JobTargetStatus { get; init; }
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
                if (JobTargetStatus.HasValue)
                {
                    ExternalWrites += await db.JobPostings
                        .Where(posting => posting.Id == JobId)
                        .ExecuteUpdateAsync(
                            setters => setters.SetProperty(posting => posting.Status, JobTargetStatus.Value),
                            cancellationToken);
                }
                if (ApplicationId != 0)
                {
                    ExternalWrites += await db.Applications
                        .Where(application => application.Id == ApplicationId)
                        .ExecuteUpdateAsync(
                            setters => setters.SetProperty(application => application.CurrentStatus, Status),
                            cancellationToken);
                }
            }

            return result;
        }
    }

    /// <summary>Fails (or cancels on) the first status-history insert for one call.</summary>
    private sealed class FailFirstStatusInsertInterceptor(CancellationTokenSource? cancel = null)
        : DbCommandInterceptor
    {
        private int armed;

        public void Arm() => Volatile.Write(ref armed, 1);

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref armed) == 1
                && command.CommandText.Contains(
                    "INSERT INTO \"ApplicationStatusHistories\"", StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Exchange(ref armed, 0);
                if (cancel is not null)
                {
                    cancel.Cancel();
                    throw new OperationCanceledException(cancel.Token);
                }
                throw new DbUpdateException("Status history insert failed.");
            }

            return result;
        }
    }

    private sealed class CancelingRealtime : INotificationRealtime
    {
        public IDisposable Subscribe(string userId, Func<Task> callback) => new NoopSubscription();

        public Task PublishAsync(string userId, CancellationToken cancellationToken = default) =>
            throw new OperationCanceledException();

        private sealed class NoopSubscription : IDisposable
        {
            public void Dispose() { }
        }
    }
}
