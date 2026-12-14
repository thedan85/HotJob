using System.Data.Common;
using System.Text.Json;
using hotjob.Data;
using hotjob.Models.Application;
using hotjob.Models.Job;
using hotjob.Models.ML;
using hotjob.Models.Resume;
using hotjob.Models.Users;
using hotjob.Models;
using hotjob.DTOs.Candidate;
using hotjob.DTOs.Employer;
using hotjob.Repositories.Employer;
using hotjob.Services.Candidate;
using hotjob.Services.Common;
using hotjob.Services.Employer;
using hotjob.Tests.Support;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace hotjob.Tests.CandidateTests;

/// <summary>
/// Apply/withdraw rules: ownership, job state, duplicate guard, snapshot freeze,
/// history and employer notifications, and terminal-status protection.
/// </summary>
public sealed class ApplicationServiceTests
{
    private static readonly DateTimeOffset Start = new(2026, 10, 27, 8, 0, 0, TimeSpan.Zero);

    private static ApplicationService NewService(TestFixture fx, FakeTimeProvider clock) =>
        new(fx.Db, clock, NullLogger<ApplicationService>.Instance);

    private sealed record JobHarness(
        int CompanyId,
        int JobId,
        string JobTitle,
        IReadOnlyList<string> ActiveEmployerUserIds,
        string PendingEmployerUserId,
        string OtherCompanyEmployerUserId,
        string InactiveEmployerUserId,
        string DisabledUserEmployerUserId);

    private static async Task<JobHarness> SeedJobAsync(
        TestFixture fx,
        JobStatus status = JobStatus.Published,
        DateTime? expiry = null,
        string title = "Backend Engineer",
        CompanyStatus companyStatus = CompanyStatus.Approved)
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var company = new CompanyProfile
        {
            CompanyName = $"Co {suffix}",
            Status = companyStatus
        };
        fx.Db.CompanyProfiles.Add(company);
        await fx.Db.SaveChangesAsync();

        var activeIds = new List<string>();
        for (var index = 0; index < 2; index++)
        {
            var user = await fx.SeedUserAsync($"active{index}-{suffix}@example.com", "Str0ng!Pass1", AppRoles.Employer);
            fx.Db.Employers.Add(new Employer
            {
                UserId = user.Id,
                CompanyProfileId = company.Id,
                FullName = $"Active {index}",
                MembershipStatus = MembershipStatus.Active,
                IsOwner = index == 0
            });
            activeIds.Add(user.Id);
        }

        var pending = await fx.SeedUserAsync($"pending-{suffix}@example.com", "Str0ng!Pass1", AppRoles.Employer);
        fx.Db.Employers.Add(new Employer
        {
            UserId = pending.Id,
            CompanyProfileId = company.Id,
            FullName = "Pending",
            MembershipStatus = MembershipStatus.Pending
        });

        var inactive = await fx.SeedUserAsync($"inactive-{suffix}@example.com", "Str0ng!Pass1", AppRoles.Employer);
        fx.Db.Employers.Add(new Employer
        {
            UserId = inactive.Id,
            CompanyProfileId = company.Id,
            FullName = "Inactive",
            MembershipStatus = MembershipStatus.Active,
            IsActive = false
        });

        var disabled = await fx.SeedUserAsync($"disabled-{suffix}@example.com", "Str0ng!Pass1", AppRoles.Employer);
        disabled.IsActive = false;
        await fx.UserManager.UpdateAsync(disabled);
        fx.Db.Employers.Add(new Employer
        {
            UserId = disabled.Id,
            CompanyProfileId = company.Id,
            FullName = "Disabled user",
            MembershipStatus = MembershipStatus.Active
        });

        var otherCompany = new CompanyProfile
        {
            CompanyName = $"Other {suffix}",
            Status = companyStatus
        };
        fx.Db.CompanyProfiles.Add(otherCompany);
        var otherUser = await fx.SeedUserAsync($"other-{suffix}@example.com", "Str0ng!Pass1", AppRoles.Employer);
        fx.Db.Employers.Add(new Employer
        {
            UserId = otherUser.Id,
            CompanyProfileId = otherCompany.Id,
            FullName = "Other",
            MembershipStatus = MembershipStatus.Active
        });
        await fx.Db.SaveChangesAsync();

        var job = new JobPosting
        {
            CompanyProfileId = company.Id,
            Title = title,
            Description = "Build APIs.",
            Status = status,
            ExpiryDate = expiry
        };
        fx.Db.JobPostings.Add(job);
        await fx.Db.SaveChangesAsync();

        return new JobHarness(company.Id, job.Id, title, activeIds, pending.Id, otherUser.Id,
            inactive.Id, disabled.Id);
    }

    private static async Task<(string UserId, int CandidateId)> SeedCandidateAsync(
        TestFixture fx,
        string email = "candidate@example.com",
        string fullName = "Lan Nguyen")
    {
        var user = await fx.SeedUserAsync(email, "Str0ng!Pass1", AppRoles.Candidate);
        var candidate = new Candidate { UserId = user.Id, FullName = fullName };
        fx.Db.Candidates.Add(candidate);
        await fx.Db.SaveChangesAsync();
        return (user.Id, candidate.Id);
    }

    private static async Task<int> SeedResumeAsync(
        TestFixture fx,
        int candidateId,
        string title = "Backend CV",
        string? summary = "3 years .NET + SQL.",
        string? fileUrl = "/uploads/cv/1/cv.pdf",
        bool isPrimary = true)
    {
        var resume = new Resume
        {
            CandidateId = candidateId,
            Title = title,
            Summary = summary,
            FileUrl = fileUrl,
            IsPrimary = isPrimary,
            CreatedAt = Start.UtcDateTime
        };
        fx.Db.Resumes.Add(resume);
        await fx.Db.SaveChangesAsync();
        return resume.Id;
    }

    private static async Task<int> SeedApplicationAsync(
        TestFixture fx,
        int jobId,
        int resumeId,
        int candidateId,
        ApplicationStatus status,
        DateTime? appliedAt = null)
    {
        var application = new Application
        {
            JobPostingId = jobId,
            ResumeId = resumeId,
            CandidateId = candidateId,
            CurrentStatus = status,
            AppliedAt = appliedAt ?? Start.UtcDateTime
        };
        fx.Db.Applications.Add(application);
        await fx.Db.SaveChangesAsync();
        return application.Id;
    }

    private static async Task<int> SeedInterviewAsync(
        TestFixture fx,
        int applicationId,
        InterviewStatus status,
        long revision = 0,
        int round = 1)
    {
        var interview = new Interview
        {
            ApplicationId = applicationId,
            Round = round,
            InterviewDate = Start.UtcDateTime.AddDays(1),
            InterviewType = InterviewType.Online,
            Status = status,
            Revision = revision
        };
        fx.Db.Interviews.Add(interview);
        await fx.Db.SaveChangesAsync();
        return interview.Id;
    }

    private static void DetachAll(TestFixture fx)
    {
        foreach (var entry in fx.Db.ChangeTracker.Entries().ToArray())
            entry.State = EntityState.Detached;
    }

    [Fact]
    public async Task ApplyAsync_Success_FreezesSnapshotWritesHistoryAndNotifiesActiveEmployers()
    {
        await using var fx = await TestFixture.CreateAsync();
        var clock = new FakeTimeProvider(Start);
        var (userId, candidateId) = await SeedCandidateAsync(fx);
        var resumeId = await SeedResumeAsync(fx, candidateId);
        var skill = new Skill { Name = "C#", Category = "Backend" };
        fx.Db.Skills.Add(skill);
        fx.Db.Educations.Add(new Education { ResumeId = resumeId, SchoolName = "HUST", Major = "CS" });
        fx.Db.WorkExperiences.Add(new WorkExperience { ResumeId = resumeId, CompanyName = "Acme", JobTitle = "Dev" });
        await fx.Db.SaveChangesAsync();
        fx.Db.ResumeSkills.Add(new ResumeSkill
        {
            ResumeId = resumeId,
            SkillId = skill.Id,
            YearsOfExperience = 3
        });
        await fx.Db.SaveChangesAsync();
        var job = await SeedJobAsync(fx);

        var result = await NewService(fx, clock).ApplyAsync(
            userId, job.JobId, resumeId, "  I would love to join.  ");

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal(ApplicationStatus.Pending, result.Data!.Status);
        Assert.Equal(Start.UtcDateTime, result.Data.AppliedAt);

        var application = await fx.Db.Applications.AsNoTracking().SingleAsync();
        Assert.Equal(job.JobId, application.JobPostingId);
        Assert.Equal(resumeId, application.ResumeId);
        Assert.Equal(candidateId, application.CandidateId);
        Assert.Equal(ApplicationStatus.Pending, application.CurrentStatus);
        Assert.Equal("3 years .NET + SQL.", application.SnapshotSummary);
        Assert.Equal("/uploads/cv/1/cv.pdf", application.SnapshotFileUrl);
        Assert.False(string.IsNullOrWhiteSpace(application.SnapshotJson));
        var snapshot = JsonSerializer.Deserialize<ResumeSnapshot>(application.SnapshotJson!);
        Assert.NotNull(snapshot);
        Assert.Equal("Backend CV", snapshot!.Title);
        Assert.Equal("HUST", Assert.Single(snapshot.Educations).SchoolName);
        Assert.Equal("Acme", Assert.Single(snapshot.WorkExperiences).CompanyName);
        Assert.Equal("C#", Assert.Single(snapshot.Skills).SkillName);
        Assert.Equal("I would love to join.", application.CoverLetter);
        Assert.Equal(Start.UtcDateTime, application.AppliedAt);

        var history = await fx.Db.ApplicationStatusHistories.AsNoTracking().SingleAsync();
        Assert.Equal(application.Id, history.ApplicationId);
        Assert.Equal(ApplicationStatus.Pending, history.Status);
        Assert.Equal(userId, history.ChangedByUserId);
        Assert.Equal("Application submitted", history.Notes);
        Assert.Equal(Start.UtcDateTime, history.ChangedAt);

        var notifications = await fx.Db.Notifications.AsNoTracking().ToListAsync();
        Assert.Equal(job.ActiveEmployerUserIds.Count, notifications.Count);
        Assert.All(notifications, notification =>
        {
            Assert.Contains(notification.UserId, job.ActiveEmployerUserIds);
            Assert.Contains(job.JobTitle, notification.Title);
            Assert.Contains("Lan Nguyen", notification.Content);
            Assert.Contains("Backend CV", notification.Content);
            Assert.False(notification.IsRead);
            Assert.Equal(Start.UtcDateTime, notification.CreatedAt);
        });
        Assert.DoesNotContain(notifications, notification => notification.UserId == job.PendingEmployerUserId);
        Assert.DoesNotContain(notifications, notification => notification.UserId == job.OtherCompanyEmployerUserId);
        Assert.DoesNotContain(notifications, notification => notification.UserId == job.InactiveEmployerUserId);
        Assert.DoesNotContain(notifications, notification => notification.UserId == job.DisabledUserEmployerUserId);
        Assert.DoesNotContain(notifications, notification => notification.UserId == userId);
        Assert.All(notifications, notification =>
            Assert.Equal(NotificationKinds.ApplicationSubmitted, notification.Kind));
    }

    [Fact]
    public async Task ApplyAsync_Duplicate_ReturnsConflictAndCreatesNothingElse()
    {
        await using var fx = await TestFixture.CreateAsync();
        var clock = new FakeTimeProvider(Start);
        var (userId, candidateId) = await SeedCandidateAsync(fx);
        var resumeId = await SeedResumeAsync(fx, candidateId);
        var job = await SeedJobAsync(fx);
        var service = NewService(fx, clock);
        Assert.True((await service.ApplyAsync(userId, job.JobId, resumeId, null)).Success);

        var second = await service.ApplyAsync(userId, job.JobId, resumeId, "again");

        Assert.False(second.Success);
        Assert.Equal(ServiceErrorType.Conflict, second.ErrorType);
        Assert.Contains("already applied", Assert.Single(second.Errors));
        Assert.Equal(1, await fx.Db.Applications.CountAsync());
        Assert.Equal(1, await fx.Db.ApplicationStatusHistories.CountAsync());
        Assert.Equal(job.ActiveEmployerUserIds.Count, await fx.Db.Notifications.CountAsync());
    }

    [Theory]
    [InlineData(JobStatus.Draft)]
    [InlineData(JobStatus.Closed)]
    [InlineData(JobStatus.Expired)]
    [InlineData(JobStatus.PendingApproval)]
    [InlineData(JobStatus.Approved)]
    [InlineData(JobStatus.Rejected)]
    public async Task ApplyAsync_UnpublishedJob_ReturnsConflictWithoutApplication(JobStatus status)
    {
        await using var fx = await TestFixture.CreateAsync();
        var clock = new FakeTimeProvider(Start);
        var (userId, candidateId) = await SeedCandidateAsync(fx);
        var resumeId = await SeedResumeAsync(fx, candidateId);
        var job = await SeedJobAsync(fx, status);

        var result = await NewService(fx, clock).ApplyAsync(userId, job.JobId, resumeId, null);

        Assert.False(result.Success);
        Assert.Equal(ServiceErrorType.Conflict, result.ErrorType);
        Assert.Contains("not accepting applications", string.Join(" ", result.Errors));
        Assert.Equal(0, await fx.Db.Applications.CountAsync());
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    public async Task ApplyAsync_ExpiredJob_ReturnsConflictWithoutApplication(int minutesPastExpiry)
    {
        await using var fx = await TestFixture.CreateAsync();
        var clock = new FakeTimeProvider(Start);
        var (userId, candidateId) = await SeedCandidateAsync(fx);
        var resumeId = await SeedResumeAsync(fx, candidateId);
        var job = await SeedJobAsync(fx, expiry: Start.UtcDateTime.AddMinutes(minutesPastExpiry));

        var result = await NewService(fx, clock).ApplyAsync(userId, job.JobId, resumeId, null);

        Assert.False(result.Success);
        Assert.Equal(ServiceErrorType.Conflict, result.ErrorType);
        Assert.Contains("no longer accepting", string.Join(" ", result.Errors));
        Assert.Equal(0, await fx.Db.Applications.CountAsync());
    }

    [Fact]
    public async Task ApplyAsync_JobWithFutureExpiry_IsAccepted()
    {
        await using var fx = await TestFixture.CreateAsync();
        var clock = new FakeTimeProvider(Start);
        var (userId, candidateId) = await SeedCandidateAsync(fx);
        var resumeId = await SeedResumeAsync(fx, candidateId);
        var job = await SeedJobAsync(fx, expiry: Start.UtcDateTime.AddDays(1));

        var result = await NewService(fx, clock).ApplyAsync(userId, job.JobId, resumeId, null);

        Assert.True(result.Success, string.Join("; ", result.Errors));
    }

    [Fact]
    public async Task ApplyAsync_ResumeFromAnotherCandidate_IsNotFoundAndCreatesNothing()
    {
        await using var fx = await TestFixture.CreateAsync();
        var clock = new FakeTimeProvider(Start);
        var (userId, _) = await SeedCandidateAsync(fx);
        var (_, otherCandidateId) = await SeedCandidateAsync(fx, "other@example.com", "Other Person");
        var otherResumeId = await SeedResumeAsync(fx, otherCandidateId, "Other CV");
        var job = await SeedJobAsync(fx);

        var result = await NewService(fx, clock).ApplyAsync(userId, job.JobId, otherResumeId, null);

        Assert.False(result.Success);
        Assert.Equal(ServiceErrorType.NotFound, result.ErrorType);
        Assert.Equal(0, await fx.Db.Applications.CountAsync());
    }

    [Fact]
    public async Task ApplyAsync_AnonymousUser_IsUnauthorized()
    {
        await using var fx = await TestFixture.CreateAsync();
        var clock = new FakeTimeProvider(Start);
        var (_, candidateId) = await SeedCandidateAsync(fx);
        var resumeId = await SeedResumeAsync(fx, candidateId);
        var job = await SeedJobAsync(fx);

        var result = await NewService(fx, clock).ApplyAsync(null, job.JobId, resumeId, null);

        Assert.False(result.Success);
        Assert.Equal(ServiceErrorType.Unauthorized, result.ErrorType);
        Assert.Equal(0, await fx.Db.Applications.CountAsync());
    }

    [Fact]
    public async Task ApplyAsync_UserWithoutCandidateProfile_IsNotFound()
    {
        await using var fx = await TestFixture.CreateAsync();
        var clock = new FakeTimeProvider(Start);
        var ghost = await fx.SeedUserAsync("ghost@example.com", "Str0ng!Pass1", AppRoles.Candidate);
        var job = await SeedJobAsync(fx);

        var result = await NewService(fx, clock).ApplyAsync(ghost.Id, job.JobId, 1, null);

        Assert.False(result.Success);
        Assert.Equal(ServiceErrorType.NotFound, result.ErrorType);
        Assert.Contains("Candidate profile", string.Join(" ", result.Errors));
    }

    [Fact]
    public async Task ApplyAsync_UnknownJob_IsNotFound()
    {
        await using var fx = await TestFixture.CreateAsync();
        var clock = new FakeTimeProvider(Start);
        var (userId, candidateId) = await SeedCandidateAsync(fx);
        var resumeId = await SeedResumeAsync(fx, candidateId);

        var result = await NewService(fx, clock).ApplyAsync(userId, 9999, resumeId, null);

        Assert.False(result.Success);
        Assert.Equal(ServiceErrorType.NotFound, result.ErrorType);
    }

    [Fact]
    public async Task ApplyAsync_CoverLetterOverLimit_IsValidationError()
    {
        await using var fx = await TestFixture.CreateAsync();
        var clock = new FakeTimeProvider(Start);
        var (userId, candidateId) = await SeedCandidateAsync(fx);
        var resumeId = await SeedResumeAsync(fx, candidateId);
        var job = await SeedJobAsync(fx);

        var result = await NewService(fx, clock).ApplyAsync(
            userId, job.JobId, resumeId, new string('x', 2001));

        Assert.False(result.Success);
        Assert.Equal(ServiceErrorType.Validation, result.ErrorType);
        Assert.Equal(0, await fx.Db.Applications.CountAsync());
    }

    [Theory]
    [InlineData(CompanyStatus.Pending)]
    [InlineData(CompanyStatus.Rejected)]
    public async Task ApplyAsync_NonApprovedCompany_ReturnsNotFoundWithoutSideEffects(CompanyStatus companyStatus)
    {
        await using var fx = await TestFixture.CreateAsync();
        var clock = new FakeTimeProvider(Start);
        var (userId, candidateId) = await SeedCandidateAsync(fx);
        var resumeId = await SeedResumeAsync(fx, candidateId);
        var job = await SeedJobAsync(fx, companyStatus: companyStatus);

        var result = await NewService(fx, clock).ApplyAsync(
            userId, job.JobId, resumeId, "  I would love to join.  ");

        Assert.False(result.Success);
        Assert.Equal(ServiceErrorType.NotFound, result.ErrorType);
        Assert.Contains("Job not found.", string.Join(" ", result.Errors));
        Assert.Equal(0, await fx.Db.Applications.CountAsync());
        Assert.Equal(0, await fx.Db.ApplicationStatusHistories.CountAsync());
        Assert.Equal(0, await fx.Db.Notifications.CountAsync());
    }

    [Fact]
    public async Task GetApplyContextAsync_ReturnsPrimaryFirstAndAlreadyAppliedState()
    {
        await using var fx = await TestFixture.CreateAsync();
        var clock = new FakeTimeProvider(Start);
        var (userId, candidateId) = await SeedCandidateAsync(fx);
        var primaryId = await SeedResumeAsync(fx, candidateId, "Primary CV", isPrimary: true);
        await SeedResumeAsync(fx, candidateId, "Secondary CV", isPrimary: false);
        var job = await SeedJobAsync(fx);
        var applicationId = await SeedApplicationAsync(
            fx, job.JobId, primaryId, candidateId, ApplicationStatus.Viewed);

        var result = await NewService(fx, clock).GetApplyContextAsync(userId, job.JobId);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.True(result.Data!.AlreadyApplied);
        Assert.Equal(applicationId, result.Data.ApplicationId);
        Assert.Equal(ApplicationStatus.Viewed, result.Data.CurrentStatus);
        Assert.Equal(2, result.Data.Resumes.Count);
        Assert.Equal(primaryId, result.Data.Resumes[0].Id);
        Assert.True(result.Data.Resumes[0].IsPrimary);
    }

    [Theory]
    [InlineData(ApplicationStatus.Pending)]
    [InlineData(ApplicationStatus.Viewed)]
    [InlineData(ApplicationStatus.Shortlisted)]
    [InlineData(ApplicationStatus.Interviewing)]
    public async Task WithdrawAsync_InProgressStatus_SucceedsAndWritesHistory(ApplicationStatus current)
    {
        await using var fx = await TestFixture.CreateAsync();
        var clock = new FakeTimeProvider(Start);
        var (userId, candidateId) = await SeedCandidateAsync(fx);
        var resumeId = await SeedResumeAsync(fx, candidateId);
        var job = await SeedJobAsync(fx);
        var applicationId = await SeedApplicationAsync(fx, job.JobId, resumeId, candidateId, current);

        var result = await NewService(fx, clock).WithdrawAsync(userId, applicationId);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        var stored = await fx.Db.Applications.AsNoTracking().SingleAsync(row => row.Id == applicationId);
        Assert.Equal(ApplicationStatus.Withdrawn, stored.CurrentStatus);

        var history = await fx.Db.ApplicationStatusHistories.AsNoTracking()
            .SingleAsync(entry => entry.ApplicationId == applicationId);
        Assert.Equal(ApplicationStatus.Withdrawn, history.Status);
        Assert.Equal(userId, history.ChangedByUserId);
        Assert.Equal("Withdrawn by candidate", history.Notes);
        Assert.Equal(Start.UtcDateTime, history.ChangedAt);
    }

    [Fact]
    public async Task WithdrawAsync_CancelsOnlyScheduledInterviewsAndBumpsTheirRevisions()
    {
        await using var fx = await TestFixture.CreateAsync();
        var clock = new FakeTimeProvider(Start);
        var (userId, candidateId) = await SeedCandidateAsync(fx);
        var resumeId = await SeedResumeAsync(fx, candidateId);
        var job = await SeedJobAsync(fx);
        var applicationId = await SeedApplicationAsync(
            fx, job.JobId, resumeId, candidateId, ApplicationStatus.Interviewing);
        var scheduledId = await SeedInterviewAsync(fx, applicationId, InterviewStatus.Scheduled, revision: 0);
        var scheduledLaterId = await SeedInterviewAsync(
            fx, applicationId, InterviewStatus.Scheduled, revision: 5, round: 2);
        var completedId = await SeedInterviewAsync(fx, applicationId, InterviewStatus.Completed, revision: 3);
        var cancelledId = await SeedInterviewAsync(fx, applicationId, InterviewStatus.Cancelled, revision: 2);

        var otherJob = await SeedJobAsync(fx);
        var otherApplicationId = await SeedApplicationAsync(
            fx, otherJob.JobId, resumeId, candidateId, ApplicationStatus.Interviewing);
        var otherScheduledId = await SeedInterviewAsync(
            fx, otherApplicationId, InterviewStatus.Scheduled, revision: 0);

        var result = await NewService(fx, clock).WithdrawAsync(userId, applicationId);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        var stored = await fx.Db.Applications.AsNoTracking().SingleAsync(row => row.Id == applicationId);
        Assert.Equal(ApplicationStatus.Withdrawn, stored.CurrentStatus);
        var history = await fx.Db.ApplicationStatusHistories.AsNoTracking()
            .SingleAsync(entry => entry.ApplicationId == applicationId);
        Assert.Equal(ApplicationStatus.Withdrawn, history.Status);

        var interviews = await fx.Db.Interviews.AsNoTracking().ToDictionaryAsync(row => row.Id);
        Assert.Equal(InterviewStatus.Cancelled, interviews[scheduledId].Status);
        Assert.Equal(1L, interviews[scheduledId].Revision);
        Assert.Equal(InterviewStatus.Cancelled, interviews[scheduledLaterId].Status);
        Assert.Equal(6L, interviews[scheduledLaterId].Revision);
        Assert.Equal(InterviewStatus.Completed, interviews[completedId].Status);
        Assert.Equal(3L, interviews[completedId].Revision);
        Assert.Equal(InterviewStatus.Cancelled, interviews[cancelledId].Status);
        Assert.Equal(2L, interviews[cancelledId].Revision);
        Assert.Equal(InterviewStatus.Scheduled, interviews[otherScheduledId].Status);
        Assert.Equal(0L, interviews[otherScheduledId].Revision);
    }

    [Fact]
    public async Task WithdrawAsync_FailedSave_RollsBackStatusHistoryAndInterviewCancellation()
    {
        var connectionString =
            $"Data Source=withdraw-atomic-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        var fail = new FailFirstWithdrawSaveInterceptor();
        await using var fx = await TestFixture.CreateAsync(
            services => services.AddDbContext<ApplicationDbContext>(options => options.AddInterceptors(fail)),
            connectionString);
        var clock = new FakeTimeProvider(Start);
        var (userId, candidateId) = await SeedCandidateAsync(fx);
        var resumeId = await SeedResumeAsync(fx, candidateId);
        var job = await SeedJobAsync(fx);
        var applicationId = await SeedApplicationAsync(
            fx, job.JobId, resumeId, candidateId, ApplicationStatus.Interviewing);
        var interviewId = await SeedInterviewAsync(fx, applicationId, InterviewStatus.Scheduled, revision: 0);
        DetachAll(fx);
        var service = NewService(fx, clock);
        fail.Arm();

        await Assert.ThrowsAsync<DbUpdateException>(() => service.WithdrawAsync(userId, applicationId));

        var stored = await fx.Db.Applications.AsNoTracking().SingleAsync(row => row.Id == applicationId);
        Assert.Equal(ApplicationStatus.Interviewing, stored.CurrentStatus);
        var interview = await fx.Db.Interviews.AsNoTracking().SingleAsync(row => row.Id == interviewId);
        Assert.Equal(InterviewStatus.Scheduled, interview.Status);
        Assert.Equal(0L, interview.Revision);
        Assert.Empty(fx.Db.ApplicationStatusHistories.AsNoTracking());

        var retry = await service.WithdrawAsync(userId, applicationId);

        Assert.True(retry.Success, string.Join("; ", retry.Errors));
        Assert.Equal(ApplicationStatus.Withdrawn,
            (await fx.Db.Applications.AsNoTracking().SingleAsync(row => row.Id == applicationId)).CurrentStatus);
        interview = await fx.Db.Interviews.AsNoTracking().SingleAsync(row => row.Id == interviewId);
        Assert.Equal(InterviewStatus.Cancelled, interview.Status);
        Assert.Equal(1L, interview.Revision);
        Assert.Single(fx.Db.ApplicationStatusHistories.AsNoTracking());
    }

    [Fact]
    public async Task WithdrawAsync_ExternalRejectionLandingFirst_ConflictsAndWritesNothing()
    {
        var connectionString =
            $"Data Source=withdraw-race-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        await using var fx = await TestFixture.CreateAsync(sqliteConnectionString: connectionString);
        var clock = new FakeTimeProvider(Start);
        var (userId, candidateId) = await SeedCandidateAsync(fx);
        var resumeId = await SeedResumeAsync(fx, candidateId);
        var job = await SeedJobAsync(fx);
        var applicationId = await SeedApplicationAsync(
            fx, job.JobId, resumeId, candidateId, ApplicationStatus.Interviewing);
        var interviewId = await SeedInterviewAsync(fx, applicationId, InterviewStatus.Scheduled, revision: 0);
        DetachAll(fx);

        // An employer rejection lands after the withdrawal's selection but
        // before its compare-and-swap write.
        var race = new RejectApplicationInterceptor(connectionString) { ApplicationId = applicationId };
        await using var racingFx = await TestFixture.CreateAsync(
            services => services.AddDbContext<ApplicationDbContext>(options => options.AddInterceptors(race)),
            connectionString);
        var service = NewService(racingFx, clock);
        race.Arm();

        var result = await service.WithdrawAsync(userId, applicationId);

        Assert.False(result.Success);
        Assert.Equal(ServiceErrorType.Conflict, result.ErrorType);
        Assert.Contains("changed from Interviewing", string.Join(" ", result.Errors));
        Assert.Equal(1, race.ExternalWrites);
        Assert.Equal(ApplicationStatus.Rejected,
            (await racingFx.Db.Applications.AsNoTracking().SingleAsync(row => row.Id == applicationId)).CurrentStatus);
        var interview = await racingFx.Db.Interviews.AsNoTracking().SingleAsync(row => row.Id == interviewId);
        Assert.Equal(InterviewStatus.Scheduled, interview.Status);
        Assert.Equal(0L, interview.Revision);
        Assert.Empty(fx.Db.ApplicationStatusHistories.AsNoTracking());

        // Same-context retry reads the winning status and conflicts up front.
        var retry = await service.WithdrawAsync(userId, applicationId);
        Assert.False(retry.Success);
        Assert.Equal(ServiceErrorType.Conflict, retry.ErrorType);
        Assert.Contains("can no longer be withdrawn", string.Join(" ", retry.Errors));
        Assert.Empty(fx.Db.ApplicationStatusHistories.AsNoTracking());
    }

    [Fact]
    public async Task WithdrawAsync_ScheduledInterview_IsCancelledButCompletedInterviewUnchanged()
    {
        await using var fx = await TestFixture.CreateAsync();
        var clock = new FakeTimeProvider(Start);
        var (userId, candidateId) = await SeedCandidateAsync(fx);
        var resumeId = await SeedResumeAsync(fx, candidateId);
        var job = await SeedJobAsync(fx);
        var applicationId = await SeedApplicationAsync(fx, job.JobId, resumeId, candidateId, ApplicationStatus.Interviewing);
        var scheduled = new Interview
        {
            ApplicationId = applicationId,
            InterviewDate = Start.UtcDateTime.AddDays(2),
            Status = InterviewStatus.Scheduled
        };
        var completed = new Interview
        {
            ApplicationId = applicationId,
            InterviewDate = Start.UtcDateTime.AddDays(-1),
            Status = InterviewStatus.Completed
        };
        fx.Db.Interviews.AddRange(scheduled, completed);
        await fx.Db.SaveChangesAsync();
        fx.Db.ChangeTracker.Clear();

        var result = await NewService(fx, clock).WithdrawAsync(userId, applicationId);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        var statuses = await fx.Db.Interviews.AsNoTracking()
            .Where(row => row.ApplicationId == applicationId)
            .OrderBy(row => row.Id)
            .Select(row => row.Status)
            .ToListAsync();
        Assert.Equal([InterviewStatus.Cancelled, InterviewStatus.Completed], statuses);
    }

    [Theory]
    [InlineData(ApplicationStatus.Rejected)]
    [InlineData(ApplicationStatus.Withdrawn)]
    public async Task WithdrawAsync_TerminalStatus_ReturnsConflictAndWritesNothing(ApplicationStatus current)
    {
        await using var fx = await TestFixture.CreateAsync();
        var clock = new FakeTimeProvider(Start);
        var (userId, candidateId) = await SeedCandidateAsync(fx);
        var resumeId = await SeedResumeAsync(fx, candidateId);
        var job = await SeedJobAsync(fx);
        var applicationId = await SeedApplicationAsync(fx, job.JobId, resumeId, candidateId, current);

        var result = await NewService(fx, clock).WithdrawAsync(userId, applicationId);

        Assert.False(result.Success);
        Assert.Equal(ServiceErrorType.Conflict, result.ErrorType);
        Assert.Contains("can no longer be withdrawn", string.Join(" ", result.Errors));
        var stored = await fx.Db.Applications.AsNoTracking().SingleAsync(row => row.Id == applicationId);
        Assert.Equal(current, stored.CurrentStatus);
        Assert.Equal(0, await fx.Db.ApplicationStatusHistories.CountAsync());
    }

    [Fact]
    public async Task WithdrawAsync_Offered_SucceedsCancelsScheduledAndNotifiesEmployersWithJobId()
    {
        await using var fx = await TestFixture.CreateAsync();
        var clock = new FakeTimeProvider(Start);
        var (userId, candidateId) = await SeedCandidateAsync(fx);
        var resumeId = await SeedResumeAsync(fx, candidateId);
        var job = await SeedJobAsync(fx);
        var applicationId = await SeedApplicationAsync(
            fx, job.JobId, resumeId, candidateId, ApplicationStatus.Offered);
        var scheduledId = await SeedInterviewAsync(fx, applicationId, InterviewStatus.Scheduled);
        var completedId = await SeedInterviewAsync(
            fx, applicationId, InterviewStatus.Completed, revision: 3, round: 2);

        var result = await NewService(fx, clock).WithdrawAsync(userId, applicationId);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal(ApplicationStatus.Withdrawn,
            (await fx.Db.Applications.AsNoTracking().SingleAsync(row => row.Id == applicationId)).CurrentStatus);
        var interviews = await fx.Db.Interviews.AsNoTracking().ToDictionaryAsync(row => row.Id);
        Assert.Equal(InterviewStatus.Cancelled, interviews[scheduledId].Status);
        Assert.Equal(1L, interviews[scheduledId].Revision);
        Assert.Equal(InterviewStatus.Completed, interviews[completedId].Status);
        Assert.Equal(3L, interviews[completedId].Revision);
        var history = await fx.Db.ApplicationStatusHistories.AsNoTracking()
            .SingleAsync(entry => entry.ApplicationId == applicationId && entry.Status == ApplicationStatus.Withdrawn);
        Assert.Equal(userId, history.ChangedByUserId);
        var notes = await fx.Db.Notifications.AsNoTracking().ToListAsync();
        Assert.Equal(2, notes.Count);
        Assert.All(notes, note =>
        {
            Assert.Equal(NotificationKinds.ApplicationWithdrawn, note.Kind);
            Assert.Equal(job.JobId, note.RelatedJobPostingId);
            Assert.Contains(job.JobTitle, note.Content);
        });
    }

    [Theory]
    [InlineData(ApplicationStatus.Withdrawn)]
    [InlineData(ApplicationStatus.Rejected)]
    public async Task ApplyAsync_AfterTerminalRevivesSameRowPreservesHistoryAndClearsMatchScores(ApplicationStatus previous)
    {
        await using var fx = await TestFixture.CreateAsync();
        var initialClock = new FakeTimeProvider(Start);
        var (userId, candidateId) = await SeedCandidateAsync(fx);
        var oldResumeId = await SeedResumeAsync(fx, candidateId, "Old CV", "old summary", "/uploads/cv/old.pdf");
        var newResumeId = await SeedResumeAsync(fx, candidateId, "New CV", "new summary", "/uploads/cv/new.pdf", isPrimary: false);
        var job = await SeedJobAsync(fx);
        var applicationId = await SeedApplicationAsync(
            fx, job.JobId, oldResumeId, candidateId, previous);
        var row = await fx.Db.Applications.SingleAsync(entry => entry.Id == applicationId);
        row.CoverLetter = "old cover";
        row.SnapshotSummary = "old summary";
        row.SnapshotFileUrl = "/uploads/cv/old.pdf";
        row.SnapshotJson = "{\"old\":true}";
        row.JobSnapshotJson = "{\"oldJob\":true}";
        fx.Db.ApplicationStatusHistories.Add(new ApplicationStatusHistory
        {
            ApplicationId = applicationId,
            Status = previous,
            ChangedByUserId = userId,
            Notes = "earlier decision",
            ChangedAt = Start.UtcDateTime
        });
        fx.Db.MatchScores.AddRange(
            new MatchScore { JobPostingId = job.JobId, ResumeId = oldResumeId, MatchPercentage = 91, AlgorithmUsed = MatchScore.CoverageAlgorithm },
            new MatchScore { JobPostingId = job.JobId, ResumeId = newResumeId, MatchPercentage = 55, AlgorithmUsed = MatchScore.CoverageAlgorithm });
        await fx.Db.SaveChangesAsync();
        DetachAll(fx);

        var context = await NewService(fx, initialClock).GetApplyContextAsync(userId, job.JobId);
        Assert.True(context.Success, string.Join("; ", context.Errors));
        Assert.False(context.Data!.AlreadyApplied);
        Assert.Equal(previous, context.Data.CurrentStatus);

        var later = Start.AddDays(7);
        var result = await NewService(fx, new FakeTimeProvider(later))
            .ApplyAsync(userId, job.JobId, newResumeId, "fresh cover");

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal(applicationId, result.Data!.ApplicationId);
        Assert.Equal(ApplicationStatus.Pending, result.Data.Status);
        Assert.Equal(later.UtcDateTime, result.Data.AppliedAt);
        Assert.Single(fx.Db.Applications.AsNoTracking());
        var revived = await fx.Db.Applications.AsNoTracking().SingleAsync();
        Assert.Equal(newResumeId, revived.ResumeId);
        Assert.Equal("fresh cover", revived.CoverLetter);
        Assert.Equal("new summary", revived.SnapshotSummary);
        Assert.Equal("/uploads/cv/new.pdf", revived.SnapshotFileUrl);
        Assert.Contains("New CV", revived.SnapshotJson);
        Assert.False(revived.IsSynthetic);
        Assert.Equal(2, revived.Cycle);
        var histories = await fx.Db.ApplicationStatusHistories.AsNoTracking()
            .Where(entry => entry.ApplicationId == applicationId)
            .OrderBy(entry => entry.Id).ToListAsync();
        Assert.Equal(2, histories.Count);
        Assert.Equal(previous, histories[0].Status);
        Assert.Equal("earlier decision", histories[0].Notes);
        Assert.Equal(ApplicationStatus.Pending, histories[1].Status);
        Assert.Equal("Application resubmitted", histories[1].Notes);
        Assert.Equal(later.UtcDateTime, histories[1].ChangedAt);
        Assert.Equal(0, await fx.Db.MatchScores.AsNoTracking().CountAsync());
        var notes = await fx.Db.Notifications.AsNoTracking().ToListAsync();
        Assert.Equal(2, notes.Count);
        Assert.All(notes, note =>
        {
            Assert.Equal(NotificationKinds.ApplicationSubmitted, note.Kind);
            Assert.Equal(job.JobId, note.RelatedJobPostingId);
        });

        // An active (revived) application blocks a second apply again.
        var duplicate = await NewService(fx, new FakeTimeProvider(later))
            .ApplyAsync(userId, job.JobId, newResumeId, "again");
        Assert.False(duplicate.Success);
        Assert.Equal(ServiceErrorType.Conflict, duplicate.ErrorType);
        Assert.Single(fx.Db.Applications.AsNoTracking());
    }

    [Fact]
    public async Task ApplyAsync_CompetingApplyLandingInsideTransaction_ExactlyOneApplicationAndHistory()
    {
        var connectionString =
            $"Data Source=apply-concurrent-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        await using var fx = await TestFixture.CreateAsync(sqliteConnectionString: connectionString);
        var clock = new FakeTimeProvider(Start);
        var (userId, candidateId) = await SeedCandidateAsync(fx);
        var resumeId = await SeedResumeAsync(fx, candidateId);
        var job = await SeedJobAsync(fx);
        DetachAll(fx);

        // The competing apply lands while the outer apply's transaction is
        // opening (after its pre-tx duplicate check, before its in-tx check).
        var race = new CompetingApplyInterceptor(connectionString)
        {
            UserId = userId,
            JobId = job.JobId,
            ResumeId = resumeId,
            Clock = clock
        };
        await using var racingFx = await TestFixture.CreateAsync(
            services => services.AddDbContext<ApplicationDbContext>(options => options.AddInterceptors(race)),
            connectionString);
        race.Arm();

        var outer = await NewService(racingFx, clock).ApplyAsync(userId, job.JobId, resumeId, "outer");

        Assert.Equal(1, race.ExternalWrites);
        Assert.True(race.WinnerResult!.Success, string.Join("; ", race.WinnerResult.Errors));
        Assert.False(outer.Success);
        Assert.Equal(ServiceErrorType.Conflict, outer.ErrorType);
        Assert.Single(await racingFx.Db.Applications.AsNoTracking().ToListAsync());
        var histories = await racingFx.Db.ApplicationStatusHistories.AsNoTracking().ToListAsync();
        Assert.Single(histories);
        Assert.Equal(ApplicationStatus.Pending, histories[0].Status);
        Assert.Equal(2, await racingFx.Db.Notifications.AsNoTracking().CountAsync());
    }

    [Fact]
    public async Task ApplyAsync_OverlappingTransactions_ExactlyOneApplicationAndHistory()
    {
        var dbPath = Path.Combine(Path.GetTempPath(),
            $"hotjob-apply-barrier-{Guid.NewGuid():N}.db");
        var connectionString = $"Data Source={dbPath};Default Timeout=30";
        try
        {
            await using var fx = await TestFixture.CreateAsync(sqliteConnectionString: connectionString);
            var clock = new FakeTimeProvider(Start);
            var (userId, candidateId) = await SeedCandidateAsync(fx);
            var resumeId = await SeedResumeAsync(fx, candidateId);
            var job = await SeedJobAsync(fx);
            DetachAll(fx);

            // Both transactions are held open at a barrier inside
            // TransactionStartingAsync, then released to race their writes
            // for real on separate connections over the same database file.
            var barrier = new BarrierApplyInterceptor();
            await using var fxA = await TestFixture.CreateAsync(
                services => services.AddDbContext<ApplicationDbContext>(options => options.AddInterceptors(barrier)),
                connectionString);
            await using var fxB = await TestFixture.CreateAsync(
                services => services.AddDbContext<ApplicationDbContext>(options => options.AddInterceptors(barrier)),
                connectionString);
            barrier.Arm();

            async Task<(ServiceResult<ApplyResultDto>? Result, Exception? Error)> RunAsync(ApplicationService service)
            {
                try
                {
                    return (await service.ApplyAsync(userId, job.JobId, resumeId, "race"), null);
                }
                catch (Exception exception)
                {
                    return (null, exception);
                }
            }

            var outcomes = await Task.WhenAll(
                Task.Run(() => RunAsync(NewService(fxA, clock))),
                Task.Run(() => RunAsync(NewService(fxB, clock))));

            Assert.Equal(2, barrier.Arrivals);
            Assert.Single(outcomes, outcome => outcome.Result?.Success == true);
            var loser = Assert.Single(outcomes, outcome => outcome.Result?.Success != true);
            if (loser.Result is not null)
            {
                Assert.Equal(ServiceErrorType.Conflict, loser.Result.ErrorType);
            }
            else
            {
                // The loser may surface the busy/locked write instead of the
                // friendly conflict; the single-winner invariant must hold.
                Assert.True(
                    loser.Error is DbUpdateException or SqliteException,
                    $"Loser failed with unexpected {loser.Error?.GetType().Name}: {loser.Error?.Message}");
            }

            Assert.Single(await fxA.Db.Applications.AsNoTracking().ToListAsync());
            var histories = await fxA.Db.ApplicationStatusHistories.AsNoTracking().ToListAsync();
            Assert.Single(histories);
            Assert.Equal(ApplicationStatus.Pending, histories[0].Status);
            Assert.Equal(2, await fxA.Db.Notifications.AsNoTracking().CountAsync());
        }
        finally
        {
            foreach (var suffix in new[] { "", "-journal", "-wal", "-shm" })
            {
                try { File.Delete(dbPath + suffix); } catch { /* best-effort cleanup */ }
            }
        }
    }

    [Fact]
    public async Task UpdateStatus_StaleEmployerReadFromPriorCycle_LosesCasAfterRevival()
    {
        var connectionString =
            $"Data Source=stale-employer-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        await using var fx = await TestFixture.CreateAsync(sqliteConnectionString: connectionString);
        var clock = new FakeTimeProvider(Start);
        var (userId, candidateId) = await SeedCandidateAsync(fx);
        var resumeId = await SeedResumeAsync(fx, candidateId);
        var job = await SeedJobAsync(fx);
        var applicationId = await SeedApplicationAsync(
            fx, job.JobId, resumeId, candidateId, ApplicationStatus.Pending);
        DetachAll(fx);

        // A revival lands after the employer's read (Pending, old AppliedAt)
        // but before its CAS: the row is Pending again, yet the refreshed
        // AppliedAt cycle marker must make the stale CAS lose.
        var revivedAt = Start.UtcDateTime.AddDays(7);
        var race = new ReviveApplicationAtTransactionStartInterceptor(connectionString)
        {
            ApplicationId = applicationId,
            RevivedAt = revivedAt
        };
        await using var racingFx = await TestFixture.CreateAsync(
            services => services.AddDbContext<ApplicationDbContext>(options => options.AddInterceptors(race)),
            connectionString);
        var applicants = new ApplicantService(
            new ApplicantRepository(racingFx.Db), NullLogger<ApplicantService>.Instance, clock);
        race.Arm();

        var result = await applicants.UpdateStatusAsync(
            job.ActiveEmployerUserIds[0], applicationId,
            new UpdateStatusRequest { Status = ApplicationStatus.Viewed });

        Assert.False(result.Success);
        Assert.Equal(ServiceErrorType.Conflict, result.ErrorType);
        Assert.Equal(1, race.ExternalWrites);
        var stored = await racingFx.Db.Applications.AsNoTracking().SingleAsync(row => row.Id == applicationId);
        Assert.Equal(ApplicationStatus.Pending, stored.CurrentStatus);
        Assert.Equal(revivedAt, stored.AppliedAt);
        Assert.Empty(racingFx.Db.ApplicationStatusHistories.AsNoTracking());
        Assert.Empty(racingFx.Db.Notifications.AsNoTracking());
    }

    [Fact]
    public async Task Revival_PriorCycleInterviewsDoNotSatisfyOfferGateOrBlockSameRound()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (userId, candidateId) = await SeedCandidateAsync(fx);
        var resumeId = await SeedResumeAsync(fx, candidateId);
        var job = await SeedJobAsync(fx);
        var applicationId = await SeedApplicationAsync(
            fx, job.JobId, resumeId, candidateId, ApplicationStatus.Withdrawn);
        // Future-dated prior-cycle interview (completed early, dated after
        // the revival) with an explicit Id far above any history Id this
        // fixture will assign: unrelated identity sequences are skewed, so
        // Cycle equality is the only reason it is excluded below (the old
        // Interview.Id vs history.Id comparison would include it).
        var priorCompleted = new Interview
        {
            Id = 999_999,
            ApplicationId = applicationId,
            Round = 1,
            InterviewDate = Start.UtcDateTime.AddDays(20),
            InterviewType = InterviewType.Online,
            Status = InterviewStatus.Completed,
            Revision = 3,
            Cycle = 1
        };
        fx.Db.Interviews.Add(priorCompleted);
        await fx.Db.SaveChangesAsync();
        var priorCompletedId = priorCompleted.Id;
        var orphanScheduledId = await SeedInterviewAsync(
            fx, applicationId, InterviewStatus.Scheduled, revision: 5, round: 2);
        fx.Db.ApplicationStatusHistories.Add(new ApplicationStatusHistory
        {
            ApplicationId = applicationId,
            Status = ApplicationStatus.Withdrawn,
            ChangedByUserId = userId,
            Notes = "Withdrawn by candidate",
            ChangedAt = Start.UtcDateTime.AddDays(2)
        });
        await fx.Db.SaveChangesAsync();
        DetachAll(fx);

        var later = Start.AddDays(7);
        var clock = new FakeTimeProvider(later);
        var revived = await NewService(fx, clock).ApplyAsync(userId, job.JobId, resumeId, "again");
        Assert.True(revived.Success, string.Join("; ", revived.Errors));
        Assert.Equal(applicationId, revived.Data!.ApplicationId);
        Assert.Equal(999_999, priorCompletedId);
        var resubmitHistoryId = await fx.Db.ApplicationStatusHistories.AsNoTracking()
            .Where(row => row.ApplicationId == applicationId && row.Notes == "Application resubmitted")
            .Select(row => row.Id).SingleAsync();
        Assert.True(priorCompletedId > resubmitHistoryId,
            "Prior interview Id must exceed the revival history Id for this test to discriminate Cycle scoping.");

        Assert.Equal(2, (await fx.Db.Applications.AsNoTracking()
            .SingleAsync(row => row.Id == applicationId)).Cycle);

        // Orphaned prior-cycle Scheduled cancelled by the revival; the prior
        // Completed row is untouched history.
        var interviews = await fx.Db.Interviews.AsNoTracking().ToDictionaryAsync(row => row.Id);
        Assert.Equal(1, interviews[priorCompletedId].Cycle);
        Assert.Equal(1, interviews[orphanScheduledId].Cycle);
        Assert.Equal(InterviewStatus.Cancelled, interviews[orphanScheduledId].Status);
        Assert.Equal(6L, interviews[orphanScheduledId].Revision);
        Assert.Equal(InterviewStatus.Completed, interviews[priorCompletedId].Status);
        Assert.Equal(3L, interviews[priorCompletedId].Revision);
        DetachAll(fx);

        var owner = job.ActiveEmployerUserIds[0];
        var interviewService = new InterviewService(
            new ApplicantRepository(fx.Db), clock, NullLogger<InterviewService>.Instance);
        var applicants = new ApplicantService(
            new ApplicantRepository(fx.Db), NullLogger<ApplicantService>.Instance, clock);

        // Same round as the prior-cycle Completed interview: must not block.
        var scheduled = await interviewService.CreateAsync(owner, applicationId, new CreateInterviewRequest
        {
            Round = 1,
            InterviewDate = DateTime.SpecifyKind(Start.UtcDateTime.AddDays(8), DateTimeKind.Utc),
            InterviewType = InterviewType.Online
        });
        Assert.True(scheduled.Success, string.Join("; ", scheduled.Errors));
        var newInterviewId = scheduled.Data!.Id;
        Assert.Equal(2, (await fx.Db.Interviews.AsNoTracking()
            .SingleAsync(row => row.Id == newInterviewId)).Cycle);
        DetachAll(fx);

        // The prior Completed interview must not satisfy the offer gate for
        // this cycle (only a Scheduled current-cycle interview exists).
        var offeredEarly = await applicants.UpdateStatusAsync(owner, applicationId,
            new UpdateStatusRequest { Status = ApplicationStatus.Offered });
        Assert.False(offeredEarly.Success);
        Assert.Equal(ServiceErrorType.Conflict, offeredEarly.ErrorType);
        Assert.Equal(ApplicationStatus.Interviewing,
            (await fx.Db.Applications.AsNoTracking().SingleAsync(row => row.Id == applicationId)).CurrentStatus);
        DetachAll(fx);

        var completed = await interviewService.UpdateAsync(owner, newInterviewId,
            new UpdateInterviewRequest { Status = InterviewStatus.Completed });
        Assert.True(completed.Success, string.Join("; ", completed.Errors));
        DetachAll(fx);

        var offered = await applicants.UpdateStatusAsync(owner, applicationId,
            new UpdateStatusRequest { Status = ApplicationStatus.Offered });
        Assert.True(offered.Success, string.Join("; ", offered.Errors));
        Assert.Equal(ApplicationStatus.Offered, offered.Data!.CurrentStatus);
        var finalInterviews = await fx.Db.Interviews.AsNoTracking().ToDictionaryAsync(row => row.Id);
        Assert.Equal(InterviewStatus.Completed, finalInterviews[priorCompletedId].Status);
        Assert.Equal(3L, finalInterviews[priorCompletedId].Revision);
        Assert.Equal(InterviewStatus.Completed, finalInterviews[newInterviewId].Status);
    }

    [Fact]
    public async Task WithdrawAsync_AnotherCandidatesApplication_IsNotFoundAndUnchanged()
    {
        await using var fx = await TestFixture.CreateAsync();
        var clock = new FakeTimeProvider(Start);
        var (userId, _) = await SeedCandidateAsync(fx);
        var (_, otherCandidateId) = await SeedCandidateAsync(fx, "other@example.com", "Other Person");
        var resumeId = await SeedResumeAsync(fx, otherCandidateId, "Other CV");
        var job = await SeedJobAsync(fx);
        var applicationId = await SeedApplicationAsync(
            fx, job.JobId, resumeId, otherCandidateId, ApplicationStatus.Shortlisted);

        var result = await NewService(fx, clock).WithdrawAsync(userId, applicationId);

        Assert.False(result.Success);
        Assert.Equal(ServiceErrorType.NotFound, result.ErrorType);
        var stored = await fx.Db.Applications.AsNoTracking().SingleAsync(row => row.Id == applicationId);
        Assert.Equal(ApplicationStatus.Shortlisted, stored.CurrentStatus);
        Assert.Equal(0, await fx.Db.ApplicationStatusHistories.CountAsync());
    }

    [Fact]
    public async Task WithdrawAsync_AnonymousUser_IsUnauthorized()
    {
        await using var fx = await TestFixture.CreateAsync();
        var clock = new FakeTimeProvider(Start);
        var (_, candidateId) = await SeedCandidateAsync(fx);
        var resumeId = await SeedResumeAsync(fx, candidateId);
        var job = await SeedJobAsync(fx);
        var applicationId = await SeedApplicationAsync(
            fx, job.JobId, resumeId, candidateId, ApplicationStatus.Pending);

        var result = await NewService(fx, clock).WithdrawAsync(null, applicationId);

        Assert.False(result.Success);
        Assert.Equal(ServiceErrorType.Unauthorized, result.ErrorType);
    }

    /// <summary>Rejects the application (status only) once, at transaction start.</summary>

    [Fact]
    public async Task ApplyAsync_DisabledCandidate_IsUnauthorized()
    {
        await using var fx = await TestFixture.CreateAsync();
        var clock = new FakeTimeProvider(Start);
        var (userId, candidateId) = await SeedCandidateAsync(fx);
        var resumeId = await SeedResumeAsync(fx, candidateId);
        var job = await SeedJobAsync(fx);
        var user = await fx.UserManager.FindByIdAsync(userId);
        user!.IsActive = false;
        await fx.UserManager.UpdateAsync(user);

        var result = await NewService(fx, clock).ApplyAsync(userId, job.JobId, resumeId, null);

        Assert.False(result.Success);
        Assert.Equal(ServiceErrorType.Unauthorized, result.ErrorType);
        Assert.Equal(0, await fx.Db.Applications.CountAsync());
    }

    [Fact]
    public async Task ApplyAsync_PickedDateExpiry_StillOpenDuringVietnamDay()
    {
        await using var fx = await TestFixture.CreateAsync();
        var clock = new FakeTimeProvider(Start);
        var (userId, candidateId) = await SeedCandidateAsync(fx);
        var resumeId = await SeedResumeAsync(fx, candidateId);
        // Midnight ticks from a Vietnam date picker on 27 Oct: at 08:00 UTC
        // (15:00 ICT) the picked day is still open.
        var pickedMidnight = DateTime.SpecifyKind(Start.Date, DateTimeKind.Unspecified);
        var job = await SeedJobAsync(fx, expiry: pickedMidnight);

        var result = await NewService(fx, clock).ApplyAsync(userId, job.JobId, resumeId, null);

        Assert.True(result.Success, string.Join("; ", result.Errors));
    }

    [Fact]
    public async Task ApplyAsync_JobClosedAfterPrecheck_ReturnsConflict()
    {
        var connectionString =
            $"Data Source=apply-close-race-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        await using var fx = await TestFixture.CreateAsync(sqliteConnectionString: connectionString);
        var clock = new FakeTimeProvider(Start);
        var (userId, candidateId) = await SeedCandidateAsync(fx);
        var resumeId = await SeedResumeAsync(fx, candidateId);
        var job = await SeedJobAsync(fx);
        DetachAll(fx);

        var race = new CloseJobAtTransactionStartInterceptor(connectionString) { JobId = job.JobId };
        await using var racingFx = await TestFixture.CreateAsync(
            services => services.AddDbContext<ApplicationDbContext>(options => options.AddInterceptors(race)),
            connectionString);
        race.Arm();

        var result = await NewService(racingFx, clock).ApplyAsync(userId, job.JobId, resumeId, null);

        Assert.False(result.Success);
        Assert.Equal(ServiceErrorType.Conflict, result.ErrorType);
        Assert.Equal(0, await racingFx.Db.Applications.AsNoTracking().CountAsync());
    }

    [Fact]
    public async Task WithdrawAsync_NotifiesActiveEmployersAndCancelsScheduledInterview()
    {
        await using var fx = await TestFixture.CreateAsync();
        var clock = new FakeTimeProvider(Start);
        var (userId, candidateId) = await SeedCandidateAsync(fx);
        var resumeId = await SeedResumeAsync(fx, candidateId);
        var job = await SeedJobAsync(fx);
        var applicationId = await SeedApplicationAsync(
            fx, job.JobId, resumeId, candidateId, ApplicationStatus.Interviewing);
        var interviewId = await SeedInterviewAsync(fx, applicationId, InterviewStatus.Scheduled);
        DetachAll(fx);
        var push = new RecordingBroadcaster();
        var service = new ApplicationService(fx.Db, clock, NullLogger<ApplicationService>.Instance, push);

        var result = await service.WithdrawAsync(userId, applicationId);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal(ApplicationStatus.Withdrawn,
            (await fx.Db.Applications.AsNoTracking().SingleAsync(row => row.Id == applicationId)).CurrentStatus);
        Assert.Equal(InterviewStatus.Cancelled,
            (await fx.Db.Interviews.AsNoTracking().SingleAsync(row => row.Id == interviewId)).Status);
        var notifications = await fx.Db.Notifications.AsNoTracking().ToListAsync();
        Assert.Equal(2, notifications.Count);
        Assert.All(notifications, notification =>
        {
            Assert.Equal(NotificationKinds.ApplicationWithdrawn, notification.Kind);
            Assert.Contains(notification.UserId, job.ActiveEmployerUserIds);
        });
        Assert.Equal(job.ActiveEmployerUserIds.OrderBy(id => id, StringComparer.Ordinal),
            push.UserIds.OrderBy(id => id, StringComparer.Ordinal));
    }


    [Fact]
    public async Task ApplyAsync_EmployerMemberOfJobCompany_Rejected_UnrelatedCandidateStillApplies()
    {
        await using var fx = await TestFixture.CreateAsync();
        var clock = new FakeTimeProvider(Start);
        var job = await SeedJobAsync(fx);

        var dualUserId = job.ActiveEmployerUserIds[0];
        var dualCandidate = new Candidate { UserId = dualUserId, FullName = "Dual Profile" };
        fx.Db.Candidates.Add(dualCandidate);
        await fx.Db.SaveChangesAsync();
        var dualResumeId = await SeedResumeAsync(fx, dualCandidate.Id);
        DetachAll(fx);

        var rejected = await NewService(fx, clock).ApplyAsync(dualUserId, job.JobId, dualResumeId, null);

        Assert.False(rejected.Success);
        Assert.Equal(ServiceErrorType.Conflict, rejected.ErrorType);
        Assert.Contains("your own company", string.Join(" ", rejected.Errors));
        Assert.Equal(0, await fx.Db.Applications.AsNoTracking().CountAsync());

        var (unrelatedUserId, unrelatedCandidateId) = await SeedCandidateAsync(fx, "unrelated-apply@example.com");
        var unrelatedResumeId = await SeedResumeAsync(fx, unrelatedCandidateId);
        DetachAll(fx);

        var allowed = await NewService(fx, clock).ApplyAsync(unrelatedUserId, job.JobId, unrelatedResumeId, null);

        Assert.True(allowed.Success, string.Join("; ", allowed.Errors));
        Assert.Equal(1, await fx.Db.Applications.AsNoTracking().CountAsync());
    }

    [Fact]
    public async Task ApplyAsync_FreezesJobSnapshot_LaterJobSkillEditDoesNotChangeIt()
    {
        await using var fx = await TestFixture.CreateAsync();
        var clock = new FakeTimeProvider(Start);
        var (userId, candidateId) = await SeedCandidateAsync(fx);
        var resumeId = await SeedResumeAsync(fx, candidateId);
        var job = await SeedJobAsync(fx);
        var skill = new Skill { Name = "C# snapshot", Category = "Backend" };
        fx.Db.Skills.Add(skill);
        await fx.Db.SaveChangesAsync();
        fx.Db.JobSkills.Add(new JobSkill
        {
            JobPostingId = job.JobId,
            SkillId = skill.Id,
            ImportanceWeight = 2.5,
            MinYears = 3
        });
        var jobRow = await fx.Db.JobPostings.SingleAsync(row => row.Id == job.JobId);
        jobRow.ExperienceRequired = 4;
        await fx.Db.SaveChangesAsync();
        DetachAll(fx);

        var result = await NewService(fx, clock).ApplyAsync(userId, job.JobId, resumeId, null);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        var stored = await fx.Db.Applications.AsNoTracking().SingleAsync();
        Assert.False(string.IsNullOrWhiteSpace(stored.JobSnapshotJson));
        var snapshot = JsonSerializer.Deserialize<JobSnapshot>(stored.JobSnapshotJson!);
        Assert.NotNull(snapshot);
        Assert.Equal(4, snapshot!.ExperienceRequired);
        var frozenSkill = Assert.Single(snapshot.Skills);
        Assert.Equal(skill.Id, frozenSkill.SkillId);
        Assert.Equal(2.5, frozenSkill.ImportanceWeight);
        Assert.Equal(3, frozenSkill.MinYears);
        var frozenJson = stored.JobSnapshotJson;

        var editedSkill = await fx.Db.JobSkills.SingleAsync();
        editedSkill.ImportanceWeight = 9;
        editedSkill.MinYears = 0;
        jobRow = await fx.Db.JobPostings.SingleAsync(row => row.Id == job.JobId);
        jobRow.ExperienceRequired = 1;
        await fx.Db.SaveChangesAsync();

        var afterEdit = await fx.Db.Applications.AsNoTracking().SingleAsync();
        Assert.Equal(frozenJson, afterEdit.JobSnapshotJson);
    }

    [Fact]
    public async Task ApplyAsync_ErasureLandingAfterPrecheck_ReturnsConflictAndWritesNothing()
    {
        var connectionString =
            $"Data Source=apply-erasure-race-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        await using var fx = await TestFixture.CreateAsync(sqliteConnectionString: connectionString);
        var clock = new FakeTimeProvider(Start);
        var (userId, candidateId) = await SeedCandidateAsync(fx);
        var resumeId = await SeedResumeAsync(fx, candidateId);
        var job = await SeedJobAsync(fx);
        DetachAll(fx);

        var race = new EraseCandidateAtTransactionStartInterceptor(connectionString)
        {
            CandidateId = candidateId,
            UserId = userId
        };
        await using var racingFx = await TestFixture.CreateAsync(
            services => services.AddDbContext<ApplicationDbContext>(options => options.AddInterceptors(race)),
            connectionString);
        race.Arm();

        var result = await NewService(racingFx, clock).ApplyAsync(userId, job.JobId, resumeId, null);

        Assert.False(result.Success);
        Assert.Equal(ServiceErrorType.Conflict, result.ErrorType);
        Assert.Contains("no longer make changes", string.Join(" ", result.Errors));
        Assert.Equal(0, await racingFx.Db.Applications.AsNoTracking().CountAsync());
        Assert.Equal(0, await racingFx.Db.Notifications.AsNoTracking().CountAsync());
    }

    private sealed class EraseCandidateAtTransactionStartInterceptor(string connectionString) : DbTransactionInterceptor
    {
        private int armed;

        public int CandidateId { get; init; }
        public string UserId { get; init; } = string.Empty;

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
                var placeholder = $"deleted-{UserId}@deleted.invalid";
                await db.Users
                    .Where(user => user.Id == UserId)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(user => user.IsActive, false)
                        .SetProperty(user => user.Email, placeholder),
                        cancellationToken);
                await db.Candidates
                    .Where(candidate => candidate.Id == CandidateId)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(candidate => candidate.FullName, "Deleted user"),
                        cancellationToken);
            }

            return result;
        }
    }
    private sealed class CloseJobAtTransactionStartInterceptor(string connectionString) : DbTransactionInterceptor
    {
        private int armed;

        public int JobId { get; init; }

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
                await db.JobPostings
                    .Where(job => job.Id == JobId)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(job => job.Status, JobStatus.Draft),
                        cancellationToken);
            }

            return result;
        }
    }

    private sealed class RejectApplicationInterceptor(string connectionString) : DbTransactionInterceptor
    {
        private int armed;

        public int ApplicationId { get; init; }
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
                ExternalWrites += await db.Applications
                    .Where(application => application.Id == ApplicationId)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(application => application.CurrentStatus, ApplicationStatus.Rejected),
                        cancellationToken);
            }

            return result;
        }
    }

    /// <summary>Fails once, on the first armed save that carries a Withdrawn history row.</summary>
    private sealed class FailFirstWithdrawSaveInterceptor : SaveChangesInterceptor
    {
        private int armed;

        public void Arm() => Volatile.Write(ref armed, 1);

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref armed) == 1
                && eventData.Context!.ChangeTracker.Entries<ApplicationStatusHistory>()
                    .Any(entry => entry.State == EntityState.Added
                        && entry.Entity.Status == ApplicationStatus.Withdrawn))
            {
                Interlocked.Exchange(ref armed, 0);
                throw new DbUpdateException("Withdraw save failed.");
            }

            return ValueTask.FromResult(result);
        }
    }

    /// <summary>
    /// Holds the first armed transaction open until the second armed
    /// transaction starts, so both apply transactions genuinely overlap
    /// before either writes.
    /// </summary>
    private sealed class BarrierApplyInterceptor : DbTransactionInterceptor
    {
        private int armed;
        private int arrivals;
        private readonly TaskCompletionSource bothArrived = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Arrivals => Volatile.Read(ref arrivals);

        public void Arm() => Interlocked.Exchange(ref armed, 1);

        public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
            DbConnection connection,
            TransactionStartingEventData eventData,
            InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref armed) != 1)
                return result;

            var arrival = Interlocked.Increment(ref arrivals);
            if (arrival == 1)
                await bothArrived.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            else if (arrival == 2)
                bothArrived.TrySetResult();

            return result;
        }
    }

    /// <summary>Runs a competing apply once, at transaction start, on a second context.</summary>
    private sealed class CompetingApplyInterceptor(string connectionString) : DbTransactionInterceptor
    {
        private int armed;

        public string UserId { get; init; } = string.Empty;
        public int JobId { get; init; }
        public int ResumeId { get; init; }
        public TimeProvider Clock { get; init; } = TimeProvider.System;
        public ServiceResult<ApplyResultDto>? WinnerResult { get; private set; }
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
                var winner = new ApplicationService(db, Clock, NullLogger<ApplicationService>.Instance);
                WinnerResult = await winner.ApplyAsync(UserId, JobId, ResumeId, "inner", cancellationToken);
                ExternalWrites++;
            }

            return result;
        }
    }

    /// <summary>Simulates a revival (fresh AppliedAt, Pending again) once, at transaction start.</summary>
    private sealed class ReviveApplicationAtTransactionStartInterceptor(string connectionString) : DbTransactionInterceptor
    {
        private int armed;

        public int ApplicationId { get; init; }
        public DateTime RevivedAt { get; init; }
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
                ExternalWrites += await db.Applications
                    .Where(application => application.Id == ApplicationId)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(application => application.AppliedAt, RevivedAt)
                        .SetProperty(application => application.CurrentStatus, ApplicationStatus.Pending),
                        cancellationToken);
            }

            return result;
        }
    }
}
