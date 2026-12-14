using System.Data.Common;
using System.Text.Json;
using hotjob.Data;
using hotjob.DTOs.Employer;
using hotjob.Models;
using hotjob.Models.Application;
using hotjob.Models.Job;
using hotjob.Models.ML;
using hotjob.Models.Resume;
using hotjob.Models.Users;
using hotjob.Repositories.Employer;
using hotjob.Services.Billing;
using hotjob.Services.Candidate;
using hotjob.Services.Common;
using hotjob.Services.Employer;
using hotjob.Services.ML;
using hotjob.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace hotjob.Tests;

/// <summary>
/// Employer ATS (2.3): applicant list/search (2.3.1), resume detail (2.3.2),
/// status review (2.3.3), interview scheduling (2.3.4) and candidate
/// notifications (2.3.5), driven through the real services + repository on
/// SQLite in-memory.
/// </summary>
public sealed class EmployerAtsTests
{
    private static ApplicantService Applicants(TestFixture fx) =>
        new(new ApplicantRepository(fx.Db), NullLogger<ApplicantService>.Instance, TimeProvider.System, null,
            new MatchScoreService(
                fx.Db,
                new FakeMatchModelStore(),
                new CandidatePremiumService(fx.Db, TimeProvider.System),
                Options.Create(new MatchScoreOptions()),
                TimeProvider.System,
                NullLogger<MatchScoreService>.Instance));

    private static InterviewService Interviews(TestFixture fx) =>
        new(new ApplicantRepository(fx.Db), TimeProvider.System, NullLogger<InterviewService>.Instance);

    private static NotificationService Notifier(TestFixture fx) =>
        new(new ApplicantRepository(fx.Db), TimeProvider.System);

    // The guard loads Employer.Company through a tracked query; drop the seeded
    // state so the service reads fresh rows instead of the fixture's identity map.
    private static void Detach(TestFixture fx)
    {
        foreach (var entry in fx.Db.ChangeTracker.Entries().ToArray())
            entry.State = EntityState.Detached;
    }

    private static async Task<(string OwnerUserId, int CompanyId)> SeedEmployerAsync(
        TestFixture fx, string email)
    {
        var user = await fx.SeedUserAsync(email, "Str0ng!Pass1", AppRoles.Employer);
        var company = new CompanyProfile { CompanyName = $"Co {email}", Status = CompanyStatus.Approved };
        fx.Db.CompanyProfiles.Add(company);
        await fx.Db.SaveChangesAsync();
        fx.Db.Employers.Add(new Employer
        {
            UserId = user.Id,
            CompanyProfileId = company.Id,
            FullName = "HR",
            MembershipStatus = MembershipStatus.Active
        });
        await fx.Db.SaveChangesAsync();
        return (user.Id, company.Id);
    }

    private static async Task<(int ApplicationId, string CandidateUserId, int JobId)> SeedApplicationAsync(
        TestFixture fx,
        int companyId,
        string candidateEmail = "cand@example.com",
        string candidateName = "Cand",
        ApplicationStatus status = ApplicationStatus.Pending,
        bool withResumeDetail = false)
    {
        var candidateUser = await fx.SeedUserAsync(candidateEmail, "Str0ng!Pass1", AppRoles.Candidate);
        var candidate = new Candidate { UserId = candidateUser.Id, FullName = candidateName };
        fx.Db.Candidates.Add(candidate);
        await fx.Db.SaveChangesAsync();

        var resume = new Resume { CandidateId = candidate.Id, Title = $"{candidateName} CV" };
        fx.Db.Resumes.Add(resume);
        await fx.Db.SaveChangesAsync();

        if (withResumeDetail)
        {
            var skill = new Skill { Name = $"C# {Guid.NewGuid():N}", Category = "Backend" };
            fx.Db.Skills.Add(skill);
            await fx.Db.SaveChangesAsync();
            fx.Db.Educations.Add(new Education { ResumeId = resume.Id, SchoolName = "HUST", Major = "CS" });
            fx.Db.WorkExperiences.Add(new WorkExperience { ResumeId = resume.Id, CompanyName = "Acme", JobTitle = "Dev" });
            fx.Db.ResumeSkills.Add(new ResumeSkill { ResumeId = resume.Id, SkillId = skill.Id, YearsOfExperience = 3 });
            await fx.Db.SaveChangesAsync();
        }

        var job = new JobPosting
        {
            CompanyProfileId = companyId,
            Title = $"Dev {Guid.NewGuid():N}",
            Description = "d",
            Status = JobStatus.Published
        };
        fx.Db.JobPostings.Add(job);
        await fx.Db.SaveChangesAsync();

        var application = new Application
        {
            JobPostingId = job.Id,
            ResumeId = resume.Id,
            CandidateId = candidate.Id,
            CurrentStatus = status
        };
        fx.Db.Applications.Add(application);
        await fx.Db.SaveChangesAsync();
        return (application.Id, candidateUser.Id, job.Id);
    }

    /// <summary>
    /// Application whose job lists the given required skills and whose resume
    /// carries the given skills, with deliberately NO stored MatchScore row —
    /// the D2 precondition (applying/seed data never wrote one).
    /// </summary>
    private static async Task<int> SeedScorableApplicationAsync(
        TestFixture fx,
        int companyId,
        string email,
        string name,
        (string Name, int Years)[] resumeSkills,
        (string Name, double Weight)[] jobSkills)
    {
        var (candidate, resume) = await MatchTestData.CreateCandidateAsync(fx, email, resumeSkills);
        candidate.FullName = name;
        await fx.Db.SaveChangesAsync();

        var required = new List<(int SkillId, double Weight)>();
        foreach (var (skillName, weight) in jobSkills)
        {
            var skill = await MatchTestData.GetOrCreateSkillAsync(fx, skillName);
            required.Add((skill.Id, weight));
        }

        var job = await MatchTestData.CreateJobAsync(
            fx, companyId, required, experienceRequired: 1, title: $"Role {name} {Guid.NewGuid():N}");
        var application = await MatchTestData.CreateApplicationAsync(
            fx, job, resume, candidate, ApplicationStatus.Pending);
        return application.Id;
    }

    private static async Task<int> SeedInterviewAsync(
        TestFixture fx,
        int applicationId,
        InterviewStatus status,
        long revision = 0,
        DateTime? interviewDate = null)
    {
        var interview = new Interview
        {
            ApplicationId = applicationId,
            Round = 1,
            InterviewDate = interviewDate ?? DateTime.UtcNow.AddDays(2),
            InterviewType = InterviewType.Online,
            LocationOrLink = "https://meet.example/x",
            Status = status,
            Revision = revision
        };
        fx.Db.Interviews.Add(interview);
        await fx.Db.SaveChangesAsync();
        return interview.Id;
    }

    // 2.3.1 search applicants ------------------------------------------------

    [Fact]
    public async Task List_ScopesToOwnCompany()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (owner, companyA) = await SeedEmployerAsync(fx, "a@example.com");
        var (_, companyB) = await SeedEmployerAsync(fx, "b@example.com");
        await SeedApplicationAsync(fx, companyA, "a-cand@example.com", "Alice");
        await SeedApplicationAsync(fx, companyB, "b-cand@example.com", "Bob");
        Detach(fx);

        var result = await Applicants(fx).ListAsync(owner, new ApplicantListQuery());

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal(1, result.Data!.TotalCount);
        Assert.Equal("Alice", result.Data.Items[0].CandidateFullName);
    }

    [Fact]
    public async Task List_Search_MatchesNameOrEmail()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (owner, companyId) = await SeedEmployerAsync(fx, "hr@example.com");
        await SeedApplicationAsync(fx, companyId, "alice@example.com", "Alice Nguyen");
        await SeedApplicationAsync(fx, companyId, "bob@example.com", "Bob Tran");
        Detach(fx);

        var byName = await Applicants(fx).ListAsync(owner, new ApplicantListQuery { Search = "alice" });
        var byEmail = await Applicants(fx).ListAsync(owner, new ApplicantListQuery { Search = "bob@" });
        var none = await Applicants(fx).ListAsync(owner, new ApplicantListQuery { Search = "zzznomatch" });

        Assert.Equal(1, byName.Data!.TotalCount);
        Assert.Equal("Alice Nguyen", byName.Data.Items[0].CandidateFullName);
        Assert.Equal(1, byEmail.Data!.TotalCount);
        Assert.Equal(0, none.Data!.TotalCount);
    }

    [Fact]
    public async Task List_StatusFilter_AndPaging()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (owner, companyId) = await SeedEmployerAsync(fx, "hr@example.com");
        await SeedApplicationAsync(fx, companyId, "p1@example.com", "P1", ApplicationStatus.Pending);
        await SeedApplicationAsync(fx, companyId, "p2@example.com", "P2", ApplicationStatus.Pending);
        await SeedApplicationAsync(fx, companyId, "v1@example.com", "V1", ApplicationStatus.Viewed);
        Detach(fx);

        var pending = await Applicants(fx).ListAsync(owner, new ApplicantListQuery { Status = ApplicationStatus.Pending });
        var page = await Applicants(fx).ListAsync(owner, new ApplicantListQuery { Page = 1, PageSize = 2 });

        Assert.Equal(2, pending.Data!.TotalCount);
        Assert.Equal(3, page.Data!.TotalCount);
        Assert.Equal(2, page.Data.Items.Count);
        Assert.Equal(2, page.Data.TotalPages);
    }

    [Fact]
    public async Task List_MinMatch_FiltersByStoredPercentage()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (owner, companyId) = await SeedEmployerAsync(fx, "hr@example.com");
        var (strongApp, _, strongJob) = await SeedApplicationAsync(fx, companyId, "strong@example.com", "Strong");
        var (weakApp, _, weakJob) = await SeedApplicationAsync(fx, companyId, "weak@example.com", "Weak");
        var resumes = await fx.Db.Applications
            .AsNoTracking()
            .Where(application => application.Id == strongApp || application.Id == weakApp)
            .ToDictionaryAsync(application => application.Id, application => application.ResumeId);
        fx.Db.MatchScores.AddRange(
            new MatchScore
            {
                JobPostingId = strongJob,
                ResumeId = resumes[strongApp],
                MatchPercentage = 82,
                AlgorithmUsed = MatchScore.CoverageAlgorithm
            },
            new MatchScore
            {
                JobPostingId = weakJob,
                ResumeId = resumes[weakApp],
                MatchPercentage = 24,
                AlgorithmUsed = MatchScore.CoverageAlgorithm
            });
        await fx.Db.SaveChangesAsync();
        Detach(fx);

        var result = await Applicants(fx).ListAsync(owner, new ApplicantListQuery { MinMatch = 50 });

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal(1, result.Data!.TotalCount);
        Assert.Equal("Strong", result.Data.Items[0].CandidateFullName);
        Assert.Equal(82, result.Data.Items[0].MatchPercentage);
    }

    // D2: applicants with no stored MatchScores row must be scored (from real
    // weighted coverage) before MinMatch filtering / match sorting, not dropped.

    [Fact]
    public async Task List_MinMatch_IncludesApplicantWithoutStoredScore_WhenRealCoverageMeetsThreshold()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (owner, companyId) = await SeedEmployerAsync(fx, "hr@example.com");
        await SeedScorableApplicationAsync(
            fx, companyId, "noscore-strong@example.com", "NoScoreStrong",
            [("C#", 3), ("SQL", 2)], [("C#", 10), ("SQL", 10)]); // real coverage 100, no stored row
        Assert.Empty(await fx.Db.MatchScores.AsNoTracking().ToListAsync());
        Detach(fx);

        var result = await Applicants(fx).ListAsync(owner, new ApplicantListQuery { MinMatch = 30 });

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal(1, result.Data!.TotalCount);
        Assert.Equal("NoScoreStrong", result.Data.Items[0].CandidateFullName);
        Assert.Equal(100, result.Data.Items[0].MatchPercentage!.Value, 6);
        var stored = await fx.Db.MatchScores.AsNoTracking().SingleAsync();
        Assert.Equal(100, stored.MatchPercentage, 6);
        Assert.Equal(MatchScore.CoverageAlgorithm, stored.AlgorithmUsed);
    }

    [Fact]
    public async Task List_MinMatch_ExcludesApplicantWithoutStoredScore_WhenRealCoverageBelowThreshold()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (owner, companyId) = await SeedEmployerAsync(fx, "hr@example.com");
        await SeedScorableApplicationAsync(
            fx, companyId, "noscore-partial@example.com", "NoScorePartial",
            [("C#", 2)], [("C#", 9), ("SQL", 6)]); // real coverage 60 (9/15), below 70
        Assert.Empty(await fx.Db.MatchScores.AsNoTracking().ToListAsync());
        Detach(fx);

        var result = await Applicants(fx).ListAsync(owner, new ApplicantListQuery { MinMatch = 70 });

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal(0, result.Data!.TotalCount);
        Assert.Empty(result.Data.Items);
        // Excluded because the computed 60% is below the threshold, not
        // because no row existed: scoring persisted the real coverage.
        var stored = await fx.Db.MatchScores.AsNoTracking().SingleAsync();
        Assert.Equal(60, stored.MatchPercentage, 6);
        Assert.Equal(MatchScore.CoverageAlgorithm, stored.AlgorithmUsed);
    }

    [Fact]
    public async Task List_SortByMatch_OrdersByRealCoverage_NotMissingRow()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (owner, companyId) = await SeedEmployerAsync(fx, "hr@example.com");
        await SeedScorableApplicationAsync(
            fx, companyId, "noscore-high@example.com", "NoScoreHigh",
            [("C#", 3), ("SQL", 2)], [("C#", 10), ("SQL", 10)]); // real 100, no stored row
        var lowApp = await SeedScorableApplicationAsync(
            fx, companyId, "stored-low@example.com", "StoredLow",
            [("C#", 1)], [("C#", 4), ("SQL", 6)]); // real 40, stored below as current coverage
        var lowKeys = await fx.Db.Applications.AsNoTracking()
            .Where(application => application.Id == lowApp)
            .Select(application => new { application.JobPostingId, application.ResumeId })
            .SingleAsync();
        fx.Db.MatchScores.Add(new MatchScore
        {
            JobPostingId = lowKeys.JobPostingId,
            ResumeId = lowKeys.ResumeId,
            MatchPercentage = 40,
            AlgorithmUsed = MatchScore.CoverageAlgorithm
        });
        await fx.Db.SaveChangesAsync();
        Detach(fx);

        var result = await Applicants(fx).ListAsync(owner, new ApplicantListQuery { Sort = "match" });

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal(2, result.Data!.TotalCount);
        Assert.Equal("NoScoreHigh", result.Data.Items[0].CandidateFullName);
        Assert.Equal(100, result.Data.Items[0].MatchPercentage!.Value, 6);
        Assert.Equal("StoredLow", result.Data.Items[1].CandidateFullName);
        Assert.Equal(40, result.Data.Items[1].MatchPercentage!.Value, 6);
    }

    [Fact]
    public async Task List_MinMatch_PagingAndTotalCount_AfterScoringMissingRows()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (owner, companyId) = await SeedEmployerAsync(fx, "hr@example.com");
        await SeedScorableApplicationAsync(
            fx, companyId, "page-hundred@example.com", "Hundred",
            [("C#", 3), ("SQL", 2)], [("C#", 10), ("SQL", 10)]); // 100
        await SeedScorableApplicationAsync(
            fx, companyId, "page-sixty@example.com", "Sixty",
            [("C#", 2)], [("C#", 9), ("SQL", 6)]); // 60
        await SeedScorableApplicationAsync(
            fx, companyId, "page-fifty@example.com", "Fifty",
            [("C#", 2)], [("C#", 10), ("SQL", 10)]); // 50
        await SeedScorableApplicationAsync(
            fx, companyId, "page-zero@example.com", "Zero",
            [("SQL", 2)], [("C#", 10)]); // real 0: below MinMatch, must not count
        Detach(fx);

        var page1 = await Applicants(fx).ListAsync(owner,
            new ApplicantListQuery { MinMatch = 30, Sort = "match", Page = 1, PageSize = 2 });
        var page2 = await Applicants(fx).ListAsync(owner,
            new ApplicantListQuery { MinMatch = 30, Sort = "match", Page = 2, PageSize = 2 });

        Assert.True(page1.Success, string.Join("; ", page1.Errors));
        Assert.Equal(3, page1.Data!.TotalCount);
        Assert.Equal(2, page1.Data.TotalPages);
        Assert.Equal(["Hundred", "Sixty"],
            page1.Data.Items.Select(item => item.CandidateFullName).ToArray());
        Assert.True(page2.Success, string.Join("; ", page2.Errors));
        Assert.Equal(3, page2.Data!.TotalCount);
        Assert.Equal(2, page2.Data.TotalPages);
        Assert.Equal(["Fifty"],
            page2.Data.Items.Select(item => item.CandidateFullName).ToArray());
    }

    [Fact]
    public async Task List_JobWithNoRequiredSkills_UnscorableStaysNullAndOutOfPositiveMinMatch()
    {
        // Documented D2 edge case: a job listing no required skills has no
        // coverage denominator (Available=false, no row persisted). Such an
        // applicant is NOT invented as 0%: they cannot meet a positive
        // MinMatch, sink last under sort=match, and keep a null percentage.
        await using var fx = await TestFixture.CreateAsync();
        var (owner, companyId) = await SeedEmployerAsync(fx, "hr@example.com");
        await SeedScorableApplicationAsync(
            fx, companyId, "scorable@example.com", "Scorable",
            [("C#", 3)], [("C#", 10)]); // real 100
        var noSkillsApp = await SeedScorableApplicationAsync(
            fx, companyId, "noskills@example.com", "NoSkills",
            [("C#", 3)], []); // job lists no required skills: unscorable
        var noSkillsKeys = await fx.Db.Applications.AsNoTracking()
            .Where(application => application.Id == noSkillsApp)
            .Select(application => new { application.JobPostingId, application.ResumeId })
            .SingleAsync();
        Detach(fx);

        var filtered = await Applicants(fx).ListAsync(owner, new ApplicantListQuery { MinMatch = 30 });
        var sorted = await Applicants(fx).ListAsync(owner, new ApplicantListQuery { Sort = "match" });

        Assert.True(filtered.Success, string.Join("; ", filtered.Errors));
        Assert.Equal(1, filtered.Data!.TotalCount);
        Assert.Equal("Scorable", filtered.Data.Items[0].CandidateFullName);
        Assert.True(sorted.Success, string.Join("; ", sorted.Errors));
        Assert.Equal(2, sorted.Data!.TotalCount);
        Assert.Equal("Scorable", sorted.Data.Items[0].CandidateFullName);
        Assert.Equal(100, sorted.Data.Items[0].MatchPercentage!.Value, 6);
        Assert.Equal("NoSkills", sorted.Data.Items[1].CandidateFullName);
        Assert.Null(sorted.Data.Items[1].MatchPercentage);
        Assert.False(await fx.Db.MatchScores.AsNoTracking().AnyAsync(score =>
            score.JobPostingId == noSkillsKeys.JobPostingId && score.ResumeId == noSkillsKeys.ResumeId));
    }

    [Fact]
    public async Task List_NoEmployer_Unauthorized()
    {
        await using var fx = await TestFixture.CreateAsync();
        var stranger = await fx.SeedUserAsync("nobody@example.com");

        var result = await Applicants(fx).ListAsync(stranger.Id, new ApplicantListQuery());

        Assert.False(result.Success);
        Assert.Equal(ServiceErrorType.Unauthorized, result.ErrorType);
    }

    // 2.3.2 view applicant resume -------------------------------------------

    [Fact]
    public async Task GetDetail_ReturnsResume_Education_Experience_Skills()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (owner, companyId) = await SeedEmployerAsync(fx, "hr@example.com");
        var (appId, _, _) = await SeedApplicationAsync(
            fx, companyId, "cand@example.com", "Cand", ApplicationStatus.Pending, withResumeDetail: true);
        Detach(fx);

        var result = await Applicants(fx).GetDetailAsync(owner, appId);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        var detail = result.Data!;
        Assert.Equal("Cand", detail.CandidateFullName);
        Assert.Equal("cand@example.com", detail.CandidateEmail);
        Assert.Equal("Cand CV", detail.Resume.Title);
        Assert.Single(detail.Resume.Educations);
        Assert.Single(detail.Resume.WorkExperiences);
        Assert.Single(detail.Resume.Skills);
        Assert.Equal(3, detail.Resume.Skills[0].YearsOfExperience);
    }

    [Fact]
    public async Task GetDetail_UsesFrozenSnapshot_AfterLiveResumeChanges()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (owner, companyId) = await SeedEmployerAsync(fx, "hr@example.com");
        var (appId, _, _) = await SeedApplicationAsync(
            fx, companyId, "cand@example.com", "Cand", ApplicationStatus.Pending, withResumeDetail: true);
        var application = await fx.Db.Applications.SingleAsync(a => a.Id == appId);
        var snapshot = new ResumeSnapshot(
            "Cand CV", "frozen summary", null,
            new[] { new SnapshotEducation("Frozen U", "CS", null, null, null, null) },
            Array.Empty<SnapshotWorkExperience>(),
            Array.Empty<SnapshotSkill>());
        application.SnapshotJson = JsonSerializer.Serialize(snapshot);
        await fx.Db.SaveChangesAsync();

        var education = await fx.Db.Educations.SingleAsync();
        education.SchoolName = "Live U";
        var liveSkill = new Skill { Name = "Live only", Category = "Other" };
        fx.Db.Skills.Add(liveSkill);
        await fx.Db.SaveChangesAsync();
        fx.Db.ResumeSkills.Add(new ResumeSkill
        {
            ResumeId = application.ResumeId,
            SkillId = liveSkill.Id,
            YearsOfExperience = 1
        });
        await fx.Db.SaveChangesAsync();
        Detach(fx);

        var result = await Applicants(fx).GetDetailAsync(owner, appId);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.True(result.Data!.IsSnapshot);
        Assert.Equal("Frozen U", Assert.Single(result.Data.Resume.Educations).SchoolName);
        Assert.DoesNotContain(result.Data.Resume.Skills, skill => skill.SkillName == "Live only");
    }

    [Fact]
    public async Task GetDetail_CorruptSnapshot_FlaggedAndLiveResumeNotUsed()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (owner, companyId) = await SeedEmployerAsync(fx, "hr@example.com");
        var (appId, _, _) = await SeedApplicationAsync(
            fx, companyId, "cand@example.com", "Cand", ApplicationStatus.Pending, withResumeDetail: true);
        var application = await fx.Db.Applications.SingleAsync(a => a.Id == appId);
        application.SnapshotJson = "{broken";
        await fx.Db.SaveChangesAsync();
        Detach(fx);

        var result = await Applicants(fx).GetDetailAsync(owner, appId);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.True(result.Data!.SnapshotCorrupt);
        Assert.False(result.Data.IsSnapshot);
        Assert.Empty(result.Data.Resume.Skills);
        Assert.Empty(result.Data.Resume.Educations);
    }

    [Fact]
    public async Task UpdateStatus_InternalNotes_KeptFromCandidateNotification()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (owner, companyId) = await SeedEmployerAsync(fx, "hr@example.com");
        var (appId, candidateUserId, _) = await SeedApplicationAsync(fx, companyId);
        Detach(fx);

        var result = await Applicants(fx).UpdateStatusAsync(owner, appId, new UpdateStatusRequest
        {
            Status = ApplicationStatus.Viewed,
            Notes = "Please bring portfolio",
            InternalNotes = "weak fit, salary too high"
        });

        Assert.True(result.Success, string.Join("; ", result.Errors));
        var history = Assert.Single(result.Data!.StatusHistory);
        Assert.Contains("bring portfolio", history.Notes);
        Assert.Equal("weak fit, salary too high", history.InternalNotes);
        var notification = Assert.Single(fx.Db.Notifications.AsNoTracking().Where(n => n.UserId == candidateUserId));
        Assert.Contains("bring portfolio", notification.Content);
        Assert.DoesNotContain("weak fit", notification.Content);
    }

    [Fact]
    public async Task UpdateStatus_OverlongNotes_IsValidationError()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (owner, companyId) = await SeedEmployerAsync(fx, "hr@example.com");
        var (appId, _, _) = await SeedApplicationAsync(fx, companyId);
        Detach(fx);

        var result = await Applicants(fx).UpdateStatusAsync(owner, appId, new UpdateStatusRequest
        {
            Status = ApplicationStatus.Viewed,
            Notes = new string('x', 1001)
        });

        Assert.False(result.Success);
        Assert.Equal(ServiceErrorType.Validation, result.ErrorType);
        Assert.Equal(ApplicationStatus.Pending,
            (await fx.Db.Applications.AsNoTracking().SingleAsync(a => a.Id == appId)).CurrentStatus);
    }

    [Fact]    public async Task GetDetail_LegacyNullSnapshot_FallsBackToLiveResume()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (owner, companyId) = await SeedEmployerAsync(fx, "hr@example.com");
        var (appId, _, _) = await SeedApplicationAsync(
            fx, companyId, "cand@example.com", "Cand", ApplicationStatus.Pending, withResumeDetail: true);
        var application = await fx.Db.Applications.SingleAsync(a => a.Id == appId);
        Assert.Null(application.SnapshotJson);
        Detach(fx);

        var result = await Applicants(fx).GetDetailAsync(owner, appId);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.False(result.Data!.IsSnapshot);
        Assert.Single(result.Data.Resume.Skills);
        Assert.Contains("C#", result.Data.Resume.Skills[0].SkillName);
    }

    [Fact]
    public async Task GetDetail_History_IncludesActorEmail()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (owner, companyId) = await SeedEmployerAsync(fx, "hr@example.com");
        var (appId, _, _) = await SeedApplicationAsync(fx, companyId);
        fx.Db.ApplicationStatusHistories.Add(new ApplicationStatusHistory
        {
            ApplicationId = appId,
            Status = ApplicationStatus.Viewed,
            ChangedByUserId = owner,
            Notes = "reviewed",
            ChangedAt = new DateTime(2026, 11, 23, 9, 0, 0, DateTimeKind.Utc)
        });
        await fx.Db.SaveChangesAsync();
        Detach(fx);

        var result = await Applicants(fx).GetDetailAsync(owner, appId);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal("hr@example.com", Assert.Single(result.Data!.StatusHistory).ChangedByName);
    }

    [Fact]
    public async Task GetDetail_ForeignApplication_NotFound()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (owner, _) = await SeedEmployerAsync(fx, "hr@example.com");
        var (_, otherCompany) = await SeedEmployerAsync(fx, "other@example.com");
        var (foreignAppId, _, _) = await SeedApplicationAsync(fx, otherCompany);
        Detach(fx);

        var result = await Applicants(fx).GetDetailAsync(owner, foreignAppId);

        Assert.False(result.Success);
        Assert.Equal(ServiceErrorType.NotFound, result.ErrorType);
    }

    // 2.3.3 review/approve resume -------------------------------------------

    [Theory]
    [InlineData(ApplicationStatus.Pending, ApplicationStatus.Viewed, true, null)]
    [InlineData(ApplicationStatus.Viewed, ApplicationStatus.Shortlisted, true, null)]
    [InlineData(ApplicationStatus.Shortlisted, ApplicationStatus.Interviewing, true, null)]
    [InlineData(ApplicationStatus.Interviewing, ApplicationStatus.Offered, true, null)]
    [InlineData(ApplicationStatus.Viewed, ApplicationStatus.Rejected, true, null)]
    [InlineData(ApplicationStatus.Viewed, ApplicationStatus.Pending, false, ServiceErrorType.Conflict)]
    [InlineData(ApplicationStatus.Offered, ApplicationStatus.Rejected, true, null)]
    [InlineData(ApplicationStatus.Pending, ApplicationStatus.Withdrawn, false, ServiceErrorType.Validation)]
    public async Task UpdateStatus_EnforcesForwardOnlyTransitions(
        ApplicationStatus from, ApplicationStatus to, bool expectedSuccess, ServiceErrorType? expectedError)
    {
        await using var fx = await TestFixture.CreateAsync();
        var (owner, companyId) = await SeedEmployerAsync(fx, "hr@example.com");
        var (appId, _, _) = await SeedApplicationAsync(fx, companyId, status: from);
        Detach(fx);

        var result = await Applicants(fx).UpdateStatusAsync(owner, appId, new UpdateStatusRequest { Status = to });

        Assert.Equal(expectedSuccess, result.Success);
        if (expectedSuccess)
            Assert.Equal(to, result.Data!.CurrentStatus);
        else
            Assert.Equal(expectedError, result.ErrorType);
    }

    [Fact]
    public async Task UpdateStatus_RetractOffer_CancelsScheduledInterviewHistoryAndNotification()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (owner, companyId) = await SeedEmployerAsync(fx, "hr@example.com");
        var (appId, candidateUserId, jobId) = await SeedApplicationAsync(fx, companyId, status: ApplicationStatus.Offered);
        var scheduledId = await SeedInterviewAsync(fx, appId, InterviewStatus.Scheduled);
        var completedId = await SeedInterviewAsync(fx, appId, InterviewStatus.Completed, revision: 4);
        Detach(fx);

        var result = await Applicants(fx).UpdateStatusAsync(owner, appId, new UpdateStatusRequest
        {
            Status = ApplicationStatus.Rejected,
            Notes = "offer withdrawn"
        });

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal(ApplicationStatus.Rejected, result.Data!.CurrentStatus);
        var interviews = await fx.Db.Interviews.AsNoTracking().ToDictionaryAsync(row => row.Id);
        Assert.Equal(InterviewStatus.Cancelled, interviews[scheduledId].Status);
        Assert.Equal(1L, interviews[scheduledId].Revision);
        Assert.Equal(InterviewStatus.Completed, interviews[completedId].Status);
        Assert.Equal(4L, interviews[completedId].Revision);
        var history = Assert.Single(fx.Db.ApplicationStatusHistories.AsNoTracking());
        Assert.Equal(ApplicationStatus.Rejected, history.Status);
        Assert.Equal("offer withdrawn", history.Notes);
        var notification = Assert.Single(fx.Db.Notifications.AsNoTracking());
        Assert.Equal(candidateUserId, notification.UserId);
        Assert.Equal(NotificationKinds.ApplicationStatusChanged, notification.Kind);
        Assert.Equal(jobId, notification.RelatedJobPostingId);
    }

    [Fact]
    public async Task UpdateStatus_OfferWithOnlyScheduledInterview_IsConflictAndWritesNothing()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (owner, companyId) = await SeedEmployerAsync(fx, "hr@example.com");
        var (appId, _, _) = await SeedApplicationAsync(fx, companyId, status: ApplicationStatus.Interviewing);
        var scheduledId = await SeedInterviewAsync(fx, appId, InterviewStatus.Scheduled);
        Detach(fx);

        var result = await Applicants(fx).UpdateStatusAsync(owner, appId,
            new UpdateStatusRequest { Status = ApplicationStatus.Offered });

        Assert.False(result.Success);
        Assert.Equal(ServiceErrorType.Conflict, result.ErrorType);
        Assert.Equal(ApplicationStatus.Interviewing,
            (await fx.Db.Applications.AsNoTracking().SingleAsync(row => row.Id == appId)).CurrentStatus);
        var interview = await fx.Db.Interviews.AsNoTracking().SingleAsync(row => row.Id == scheduledId);
        Assert.Equal(InterviewStatus.Scheduled, interview.Status);
        Assert.Equal(0L, interview.Revision);
        Assert.Empty(fx.Db.ApplicationStatusHistories.AsNoTracking());
        Assert.Empty(fx.Db.Notifications.AsNoTracking());
    }

    [Fact]
    public async Task UpdateStatus_OfferWithCompletedInterview_CancelsRemainingScheduled()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (owner, companyId) = await SeedEmployerAsync(fx, "hr@example.com");
        var (appId, candidateUserId, jobId) = await SeedApplicationAsync(fx, companyId, status: ApplicationStatus.Interviewing);
        var completedId = await SeedInterviewAsync(fx, appId, InterviewStatus.Completed, revision: 2);
        var scheduledId = await SeedInterviewAsync(fx, appId, InterviewStatus.Scheduled,
            interviewDate: DateTime.UtcNow.AddDays(5));
        Detach(fx);

        var result = await Applicants(fx).UpdateStatusAsync(owner, appId,
            new UpdateStatusRequest { Status = ApplicationStatus.Offered });

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal(ApplicationStatus.Offered, result.Data!.CurrentStatus);
        var interviews = await fx.Db.Interviews.AsNoTracking().ToDictionaryAsync(row => row.Id);
        Assert.Equal(InterviewStatus.Completed, interviews[completedId].Status);
        Assert.Equal(2L, interviews[completedId].Revision);
        Assert.Equal(InterviewStatus.Cancelled, interviews[scheduledId].Status);
        Assert.Equal(1L, interviews[scheduledId].Revision);
        var notification = Assert.Single(fx.Db.Notifications.AsNoTracking());
        Assert.Equal(candidateUserId, notification.UserId);
        Assert.Equal(jobId, notification.RelatedJobPostingId);
        Assert.Contains("Offered", notification.Title);
    }

    [Fact]
    public async Task UpdateStatus_ForgedResubmittedNote_DoesNotResetCycle()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (owner, companyId) = await SeedEmployerAsync(fx, "hr@example.com");
        var (appId, _, _) = await SeedApplicationAsync(fx, companyId, status: ApplicationStatus.Interviewing);
        var completedId = await SeedInterviewAsync(fx, appId, InterviewStatus.Completed, revision: 2);
        // A forged history note using the revival text must not move the
        // cycle: the current-cycle Completed interview still counts.
        fx.Db.ApplicationStatusHistories.Add(new ApplicationStatusHistory
        {
            ApplicationId = appId,
            Status = ApplicationStatus.Viewed,
            ChangedByUserId = owner,
            Notes = "Application resubmitted",
            ChangedAt = DateTime.UtcNow
        });
        await fx.Db.SaveChangesAsync();
        Assert.Equal(1, (await fx.Db.Applications.AsNoTracking()
            .SingleAsync(row => row.Id == appId)).Cycle);
        Assert.Equal(1, (await fx.Db.Interviews.AsNoTracking()
            .SingleAsync(row => row.Id == completedId)).Cycle);
        Detach(fx);

        var result = await Applicants(fx).UpdateStatusAsync(owner, appId,
            new UpdateStatusRequest { Status = ApplicationStatus.Offered });

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal(ApplicationStatus.Offered, result.Data!.CurrentStatus);
        Assert.Equal(1, (await fx.Db.Applications.AsNoTracking()
            .SingleAsync(row => row.Id == appId)).Cycle);
    }

    [Fact]
    public async Task UpdateStatus_WritesHistoryAndNotifiesCandidate()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (owner, companyId) = await SeedEmployerAsync(fx, "hr@example.com");
        var (appId, candidateUserId, _) = await SeedApplicationAsync(fx, companyId);
        Detach(fx);

        var result = await Applicants(fx).UpdateStatusAsync(owner, appId, new UpdateStatusRequest
        {
            Status = ApplicationStatus.Viewed,
            Notes = "looks good"
        });

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal(ApplicationStatus.Viewed, result.Data!.CurrentStatus);
        Assert.Equal("looks good", result.Data.StatusHistory.Single().Notes);
        var notification = fx.Db.Notifications.Single();
        Assert.Equal(candidateUserId, notification.UserId);
        Assert.Equal("Application Viewed", notification.Title);
    }

    [Fact]
    public async Task UpdateStatus_SameStatus_WritesNoHistoryOrNotification()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (owner, companyId) = await SeedEmployerAsync(fx, "hr@example.com");
        var (appId, _, _) = await SeedApplicationAsync(fx, companyId, status: ApplicationStatus.Viewed);
        Detach(fx);

        var result = await Applicants(fx).UpdateStatusAsync(owner, appId, new UpdateStatusRequest
        {
            Status = ApplicationStatus.Viewed
        });

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Empty(fx.Db.ApplicationStatusHistories);
        Assert.Empty(fx.Db.Notifications);
    }

    // 2.3.4 create interview -------------------------------------------------

    [Fact]
    public async Task CreateInterview_Future_Succeeds_NotifiesAndLists()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (owner, companyId) = await SeedEmployerAsync(fx, "hr@example.com");
        var (appId, candidateUserId, _) = await SeedApplicationAsync(fx, companyId);
        Detach(fx);

        var created = await Interviews(fx).CreateAsync(owner, appId, new CreateInterviewRequest
        {
            InterviewDate = DateTime.UtcNow.AddDays(2),
            InterviewType = InterviewType.Online,
            LocationOrLink = "https://meet.example/x",
            Notes = "round 1"
        });

        Assert.True(created.Success, string.Join("; ", created.Errors));
        Assert.Equal(InterviewStatus.Scheduled, created.Data!.Status);

        Detach(fx);
        var list = await Interviews(fx).ListAsync(owner, appId);
        Assert.True(list.Success);
        Assert.Single(list.Data!);

        var notification = fx.Db.Notifications.Single();
        Assert.Equal(candidateUserId, notification.UserId);
        Assert.Equal("Interview scheduled", notification.Title);
    }

    [Fact]
    public async Task InterviewRound_RoundTripsThroughCreateUpdateAndList()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (owner, companyId) = await SeedEmployerAsync(fx, "rounds@example.com");
        var (appId, _, _) = await SeedApplicationAsync(fx, companyId);
        Detach(fx);

        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 27, 9, 0, 0, TimeSpan.Zero));
        var interviews = new InterviewService(new ApplicantRepository(fx.Db), clock, NullLogger<InterviewService>.Instance);
        var roundStart = new DateTimeOffset(2026, 11, 26, 9, 0, 0, TimeSpan.Zero).UtcDateTime;
        var invalid = await interviews.CreateAsync(owner, appId, new CreateInterviewRequest
        {
            InterviewDate = roundStart.AddDays(1),
            InterviewType = InterviewType.Online,
            Round = 0
        });
        Assert.False(invalid.Success);
        Assert.Equal(ServiceErrorType.Validation, invalid.ErrorType);

        var created = await interviews.CreateAsync(owner, appId, new CreateInterviewRequest
        {
            InterviewDate = roundStart.AddDays(2),
            InterviewType = InterviewType.Online,
            Round = 2
        });
        Assert.True(created.Success, string.Join("; ", created.Errors));
        Assert.Equal(2, created.Data!.Round);
        Assert.Contains("Round 2", Assert.Single(fx.Db.Notifications).Content);

        Detach(fx);
        var list = await Interviews(fx).ListAsync(owner, appId);
        Assert.Equal(2, Assert.Single(list.Data!).Round);

        var updated = await interviews.UpdateAsync(owner, created.Data.Id, new UpdateInterviewRequest
        {
            Round = 3
        });
        Assert.True(updated.Success, string.Join("; ", updated.Errors));
        Assert.Equal(3, updated.Data!.Round);
    }

    [Fact]
    public async Task UpdateInterview_Reschedules_KeepsScheduledStatus()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (owner, companyId) = await SeedEmployerAsync(fx, "hr@example.com");
        var (appId, _, _) = await SeedApplicationAsync(fx, companyId);
        Detach(fx);

        var created = await Interviews(fx).CreateAsync(owner, appId, new CreateInterviewRequest
        {
            InterviewDate = DateTime.UtcNow.AddDays(2),
            InterviewType = InterviewType.Online,
            LocationOrLink = "https://meet.example/old",
            Notes = "old"
        });
        Assert.True(created.Success, string.Join("; ", created.Errors));

        var newDate = DateTime.UtcNow.AddDays(3).Date.AddHours(10);
        var updated = await Interviews(fx).UpdateAsync(owner, created.Data!.Id, new UpdateInterviewRequest
        {
            InterviewDate = newDate,
            LocationOrLink = "Room 2",
            Notes = "moved"
        });

        Assert.True(updated.Success, string.Join("; ", updated.Errors));
        Assert.Equal(newDate, updated.Data!.InterviewDate);
        Assert.Equal("Room 2", updated.Data.LocationOrLink);
        Assert.Equal("moved", updated.Data.Notes);
        Assert.Equal(InterviewStatus.Scheduled, updated.Data.Status);
    }

    [Fact]
    public async Task UpdateInterview_Reschedules_NotifiesCandidate()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (owner, companyId) = await SeedEmployerAsync(fx, "hr@example.com");
        var (appId, candidateUserId, jobId) = await SeedApplicationAsync(fx, companyId);
        var jobTitle = (await fx.Db.JobPostings.FindAsync(jobId))!.Title;
        Detach(fx);

        var created = await Interviews(fx).CreateAsync(owner, appId, new CreateInterviewRequest
        {
            InterviewDate = DateTime.UtcNow.AddDays(2),
            InterviewType = InterviewType.Online
        });
        Assert.True(created.Success, string.Join("; ", created.Errors));
        fx.Db.Notifications.RemoveRange(fx.Db.Notifications);
        await fx.Db.SaveChangesAsync();

        var updated = await Interviews(fx).UpdateAsync(owner, created.Data!.Id, new UpdateInterviewRequest
        {
            InterviewDate = DateTime.UtcNow.AddDays(3),
            LocationOrLink = "Room 2"
        });

        Assert.True(updated.Success, string.Join("; ", updated.Errors));
        var notification = Assert.Single(fx.Db.Notifications);
        Assert.Equal(candidateUserId, notification.UserId);
        Assert.Equal("Interview updated", notification.Title);
        Assert.Contains(jobTitle, notification.Content);
    }

    [Fact]
    public async Task UpdateInterview_LongLocation_NotificationContentWithinLimit()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (owner, companyId) = await SeedEmployerAsync(fx, "hr@example.com");
        var (appId, _, _) = await SeedApplicationAsync(fx, companyId);
        Detach(fx);

        var created = await Interviews(fx).CreateAsync(owner, appId, new CreateInterviewRequest
        {
            InterviewDate = DateTime.UtcNow.AddDays(2),
            InterviewType = InterviewType.Online
        });
        Assert.True(created.Success, string.Join("; ", created.Errors));
        fx.Db.Notifications.RemoveRange(fx.Db.Notifications);
        await fx.Db.SaveChangesAsync();

        var updated = await Interviews(fx).UpdateAsync(owner, created.Data!.Id, new UpdateInterviewRequest
        {
            LocationOrLink = new string('x', 2048)
        });

        Assert.True(updated.Success, string.Join("; ", updated.Errors));
        Assert.True(Assert.Single(fx.Db.Notifications).Content!.Length <= 2000);
    }

    [Fact]
    public async Task CreateInterview_LongLocation_NotificationContentWithinLimit()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (owner, companyId) = await SeedEmployerAsync(fx, "hr@example.com");
        var (appId, _, _) = await SeedApplicationAsync(fx, companyId);
        Detach(fx);

        var created = await Interviews(fx).CreateAsync(owner, appId, new CreateInterviewRequest
        {
            InterviewDate = DateTime.UtcNow.AddDays(2),
            InterviewType = InterviewType.Online,
            LocationOrLink = new string('x', 2048)
        });

        Assert.True(created.Success, string.Join("; ", created.Errors));
        Assert.True(Assert.Single(fx.Db.Notifications).Content!.Length <= 2000);
    }

    [Fact]
    public async Task UpdateInterview_NoFields_DoesNotNotify()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (owner, companyId) = await SeedEmployerAsync(fx, "hr@example.com");
        var (appId, _, _) = await SeedApplicationAsync(fx, companyId);
        Detach(fx);

        var created = await Interviews(fx).CreateAsync(owner, appId, new CreateInterviewRequest
        {
            InterviewDate = DateTime.UtcNow.AddDays(2),
            InterviewType = InterviewType.Online
        });
        Assert.True(created.Success, string.Join("; ", created.Errors));
        fx.Db.Notifications.RemoveRange(fx.Db.Notifications);
        await fx.Db.SaveChangesAsync();

        var updated = await Interviews(fx).UpdateAsync(owner, created.Data!.Id, new UpdateInterviewRequest());

        Assert.True(updated.Success, string.Join("; ", updated.Errors));
        Assert.Empty(fx.Db.Notifications);
    }

    [Fact]
    public async Task CancelInterview_NotifiesCandidate()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (owner, companyId) = await SeedEmployerAsync(fx, "hr@example.com");
        var (appId, candidateUserId, jobId) = await SeedApplicationAsync(fx, companyId);
        var jobTitle = (await fx.Db.JobPostings.FindAsync(jobId))!.Title;
        Detach(fx);

        var created = await Interviews(fx).CreateAsync(owner, appId, new CreateInterviewRequest
        {
            InterviewDate = DateTime.UtcNow.AddDays(2),
            InterviewType = InterviewType.Online
        });
        Assert.True(created.Success, string.Join("; ", created.Errors));
        fx.Db.Notifications.RemoveRange(fx.Db.Notifications);
        await fx.Db.SaveChangesAsync();

        var cancelled = await Interviews(fx).CancelAsync(owner, created.Data!.Id);

        Assert.True(cancelled.Success, string.Join("; ", cancelled.Errors));
        var notification = Assert.Single(fx.Db.Notifications);
        Assert.Equal(candidateUserId, notification.UserId);
        Assert.Equal("Interview cancelled", notification.Title);
        Assert.Contains(jobTitle, notification.Content);
    }

    [Fact]
    public async Task CreateInterview_PastDate_Validation()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (owner, companyId) = await SeedEmployerAsync(fx, "hr@example.com");
        var (appId, _, _) = await SeedApplicationAsync(fx, companyId);
        Detach(fx);

        var result = await Interviews(fx).CreateAsync(owner, appId, new CreateInterviewRequest
        {
            InterviewDate = DateTime.UtcNow.AddDays(-1),
            InterviewType = InterviewType.Online
        });

        Assert.False(result.Success);
        Assert.Equal(ServiceErrorType.Validation, result.ErrorType);
    }

    [Fact]
    public async Task CreateInterview_MissingType_Validation()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (owner, companyId) = await SeedEmployerAsync(fx, "hr@example.com");
        var (appId, _, _) = await SeedApplicationAsync(fx, companyId);
        Detach(fx);

        var result = await Interviews(fx).CreateAsync(owner, appId, new CreateInterviewRequest
        {
            InterviewDate = DateTime.UtcNow.AddDays(1)
        });

        Assert.False(result.Success);
        Assert.Equal(ServiceErrorType.Validation, result.ErrorType);
    }

    [Fact]
    public async Task CreateInterview_FromShortlisted_AutoAdvancesToInterviewing()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (owner, companyId) = await SeedEmployerAsync(fx, "hr@example.com");
        var (appId, _, _) = await SeedApplicationAsync(fx, companyId, status: ApplicationStatus.Shortlisted);
        Detach(fx);

        var result = await Interviews(fx).CreateAsync(owner, appId, new CreateInterviewRequest
        {
            InterviewDate = DateTime.UtcNow.AddDays(1),
            InterviewType = InterviewType.Onsite
        });

        Assert.True(result.Success, string.Join("; ", result.Errors));
        var app = await fx.Db.Applications.FindAsync(appId);
        Assert.Equal(ApplicationStatus.Interviewing, app!.CurrentStatus);
        Assert.Contains(
            fx.Db.ApplicationStatusHistories,
            h => h.ApplicationId == appId && h.Status == ApplicationStatus.Interviewing);
    }

    [Fact]
    public async Task CreateInterview_TerminalStatus_Conflict()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (owner, companyId) = await SeedEmployerAsync(fx, "hr@example.com");
        var (appId, _, _) = await SeedApplicationAsync(fx, companyId, status: ApplicationStatus.Rejected);
        Detach(fx);

        var result = await Interviews(fx).CreateAsync(owner, appId, new CreateInterviewRequest
        {
            InterviewDate = DateTime.UtcNow.AddDays(1),
            InterviewType = InterviewType.Phone
        });

        Assert.False(result.Success);
        Assert.Equal(ServiceErrorType.Conflict, result.ErrorType);
    }

    [Theory]
    [InlineData(ApplicationStatus.Withdrawn)]
    [InlineData(ApplicationStatus.Rejected)]
    [InlineData(ApplicationStatus.Offered)]
    public async Task UpdateInterview_TerminalApplication_RescheduleAndComplete_ConflictWithoutChanges(
        ApplicationStatus status)
    {
        await using var fx = await TestFixture.CreateAsync();
        var (owner, companyId) = await SeedEmployerAsync(fx, "hr@example.com");
        var (appId, _, _) = await SeedApplicationAsync(fx, companyId, status: status);
        var originalDate = DateTime.UtcNow.AddDays(2);
        var interviewId = await SeedInterviewAsync(
            fx, appId, InterviewStatus.Scheduled, revision: 2, interviewDate: originalDate);
        Detach(fx);

        var rescheduled = await Interviews(fx).UpdateAsync(owner, interviewId, new UpdateInterviewRequest
        {
            InterviewDate = originalDate.AddDays(1)
        });
        var completed = await Interviews(fx).UpdateAsync(owner, interviewId, new UpdateInterviewRequest
        {
            Status = InterviewStatus.Completed
        });

        Assert.False(rescheduled.Success);
        Assert.Equal(ServiceErrorType.Conflict, rescheduled.ErrorType);
        Assert.False(completed.Success);
        Assert.Equal(ServiceErrorType.Conflict, completed.ErrorType);
        var stored = await fx.Db.Interviews.AsNoTracking().SingleAsync(row => row.Id == interviewId);
        Assert.Equal(InterviewStatus.Scheduled, stored.Status);
        Assert.Equal(2L, stored.Revision);
        Assert.Equal(originalDate, stored.InterviewDate);
        Assert.Empty(fx.Db.Notifications.AsNoTracking());
    }

    [Fact]
    public async Task CreateInterview_SameContextStaleApplicationAfterExternalWithdrawal_Conflict()
    {
        var connectionString =
            $"Data Source=create-stale-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        await using var fx = await TestFixture.CreateAsync(sqliteConnectionString: connectionString);
        var (owner, companyId) = await SeedEmployerAsync(fx, "hr@example.com");
        var (appId, _, _) = await SeedApplicationAsync(fx, companyId, status: ApplicationStatus.Pending);
        Detach(fx);

        // First schedule on this context leaves the application tracked as Pending.
        var first = await Interviews(fx).CreateAsync(owner, appId, new CreateInterviewRequest
        {
            InterviewDate = DateTime.UtcNow.AddDays(1),
            InterviewType = InterviewType.Phone
        });
        Assert.True(first.Success, string.Join("; ", first.Errors));

        // The candidate withdraws through another context (same database).
        await using var otherFx = await TestFixture.CreateAsync(sqliteConnectionString: connectionString);
        var withdrawn = await otherFx.Db.Applications
            .Where(application => application.Id == appId)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(application => application.CurrentStatus, ApplicationStatus.Withdrawn));
        Assert.Equal(1, withdrawn);

        // This context must not replay its stale tracked Pending row.
        var second = await Interviews(fx).CreateAsync(owner, appId, new CreateInterviewRequest
        {
            InterviewDate = DateTime.UtcNow.AddDays(2),
            InterviewType = InterviewType.Phone
        });

        Assert.False(second.Success);
        Assert.Equal(ServiceErrorType.Conflict, second.ErrorType);
        Assert.Single(fx.Db.Interviews.AsNoTracking());
        Assert.Equal(ApplicationStatus.Withdrawn,
            await fx.Db.Applications.AsNoTracking()
                .Where(application => application.Id == appId)
                .Select(application => application.CurrentStatus)
                .SingleAsync());
    }

    [Theory]
    [InlineData(ApplicationStatus.Pending, ApplicationStatus.Interviewing)]
    [InlineData(ApplicationStatus.Shortlisted, ApplicationStatus.Interviewing)]
    public async Task CreateInterview_WithPendingModifiedTrackedApplication_PreservesPendingEdit(
        ApplicationStatus seededStatus, ApplicationStatus expectedFinalStatus)
    {
        await using var fx = await TestFixture.CreateAsync();
        var (owner, companyId) = await SeedEmployerAsync(fx, "hr@example.com");
        var (appId, _, _) = await SeedApplicationAsync(fx, companyId, status: seededStatus);

        // Pending (unsaved) edit on this same context: the create's row lock
        // (and, for Shortlisted, its status CAS) must not discard it.
        var trackedApp = await fx.Db.Applications.SingleAsync(application => application.Id == appId);
        trackedApp.CoverLetter = "pending cover letter";
        Assert.Equal(EntityState.Modified, fx.Db.Entry(trackedApp).State);

        var result = await Interviews(fx).CreateAsync(owner, appId, new CreateInterviewRequest
        {
            InterviewDate = DateTime.UtcNow.AddDays(1),
            InterviewType = InterviewType.Phone
        });

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal(EntityState.Unchanged, fx.Db.Entry(trackedApp).State);
        Assert.Equal("pending cover letter", trackedApp.CoverLetter);
        var stored = await fx.Db.Applications.AsNoTracking().SingleAsync(application => application.Id == appId);
        Assert.Equal("pending cover letter", stored.CoverLetter);
        Assert.Equal(expectedFinalStatus, stored.CurrentStatus);
        Assert.Single(fx.Db.Interviews.AsNoTracking());
    }

    [Fact]
    public async Task CreateInterview_WithdrawalLandingAfterSelection_ConflictWithoutInterview()
    {
        var connectionString =
            $"Data Source=create-vs-withdraw-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        await using var fx = await TestFixture.CreateAsync(sqliteConnectionString: connectionString);
        var (owner, companyId) = await SeedEmployerAsync(fx, "hr@example.com");
        var (appId, candidateUserId, _) = await SeedApplicationAsync(fx, companyId, status: ApplicationStatus.Pending);
        Detach(fx);

        await using var otherFx = await TestFixture.CreateAsync(sqliteConnectionString: connectionString);
        ServiceResult? winnerResult = null;
        var race = new ExternalWinnerAtTransactionStartInterceptor(async () =>
        {
            winnerResult = await new ApplicationService(
                    otherFx.Db, TimeProvider.System, NullLogger<ApplicationService>.Instance)
                .WithdrawAsync(candidateUserId, appId);
        });
        await using var racingFx = await TestFixture.CreateAsync(
            services => services.AddDbContext<ApplicationDbContext>(options => options.AddInterceptors(race)),
            connectionString);
        race.Arm();

        // The withdrawal commits after selection but before the create's
        // application-row lock: the lock must fail and nothing is scheduled.
        var result = await Interviews(racingFx).CreateAsync(owner, appId, new CreateInterviewRequest
        {
            InterviewDate = DateTime.UtcNow.AddDays(1),
            InterviewType = InterviewType.Phone
        });

        Assert.True(winnerResult!.Success, string.Join("; ", winnerResult.Errors));
        Assert.False(result.Success);
        Assert.Equal(ServiceErrorType.Conflict, result.ErrorType);
        Assert.Contains("changed from Pending", string.Join(" ", result.Errors));
        Assert.Equal(1, race.ExternalWrites);
        Assert.Empty(racingFx.Db.Interviews.AsNoTracking());
        var notifications = Assert.Single(await racingFx.Db.Notifications.AsNoTracking().ToListAsync());
        Assert.Equal(NotificationKinds.ApplicationWithdrawn, notifications.Kind);
        Assert.Equal(owner, notifications.UserId);
        Assert.Equal(ApplicationStatus.Withdrawn,
            await racingFx.Db.Applications.AsNoTracking()
                .Where(application => application.Id == appId)
                .Select(application => application.CurrentStatus)
                .SingleAsync());
        var history = Assert.Single(await racingFx.Db.ApplicationStatusHistories.AsNoTracking().ToListAsync());
        Assert.Equal(ApplicationStatus.Withdrawn, history.Status);
    }

    [Fact]
    public async Task CreateInterview_RejectionLandingAfterSelection_ConflictAndWinnerCancelsSeededInterview()
    {
        var connectionString =
            $"Data Source=create-vs-reject-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        await using var fx = await TestFixture.CreateAsync(sqliteConnectionString: connectionString);
        var (owner, companyId) = await SeedEmployerAsync(fx, "hr@example.com");
        var (appId, candidateUserId, _) = await SeedApplicationAsync(
            fx, companyId, status: ApplicationStatus.Interviewing);
        var seededId = await SeedInterviewAsync(fx, appId, InterviewStatus.Scheduled, revision: 0);
        Detach(fx);

        await using var otherFx = await TestFixture.CreateAsync(sqliteConnectionString: connectionString);
        ServiceResult<ApplicantDetailResponse>? winnerResult = null;
        var race = new ExternalWinnerAtTransactionStartInterceptor(async () =>
        {
            winnerResult = await Applicants(otherFx).UpdateStatusAsync(owner, appId, new UpdateStatusRequest
            {
                Status = ApplicationStatus.Rejected,
                Notes = "Not a fit"
            });
        });
        await using var racingFx = await TestFixture.CreateAsync(
            services => services.AddDbContext<ApplicationDbContext>(options => options.AddInterceptors(race)),
            connectionString);
        race.Arm();

        var result = await Interviews(racingFx).CreateAsync(owner, appId, new CreateInterviewRequest
        {
            InterviewDate = DateTime.UtcNow.AddDays(1),
            InterviewType = InterviewType.Phone
        });

        Assert.True(winnerResult!.Success, string.Join("; ", winnerResult.Errors));
        Assert.False(result.Success);
        Assert.Equal(ServiceErrorType.Conflict, result.ErrorType);
        Assert.Contains("changed from Interviewing", string.Join(" ", result.Errors));
        Assert.Equal(1, race.ExternalWrites);

        // Only the winner's cancellation exists: no second interview was created.
        var stored = Assert.Single(await racingFx.Db.Interviews.AsNoTracking().ToListAsync());
        Assert.Equal(seededId, stored.Id);
        Assert.Equal(InterviewStatus.Cancelled, stored.Status);
        Assert.Equal(1L, stored.Revision);
        Assert.Equal(ApplicationStatus.Rejected,
            await racingFx.Db.Applications.AsNoTracking()
                .Where(application => application.Id == appId)
                .Select(application => application.CurrentStatus)
                .SingleAsync());
        var history = Assert.Single(await racingFx.Db.ApplicationStatusHistories.AsNoTracking().ToListAsync());
        Assert.Equal(ApplicationStatus.Rejected, history.Status);
        var note = Assert.Single(await racingFx.Db.Notifications.AsNoTracking().ToListAsync());
        Assert.Equal(candidateUserId, note.UserId);
        Assert.Equal(NotificationKinds.ApplicationStatusChanged, note.Kind);
    }

    [Fact]
    public async Task GetOwnedForUpdate_PreservesPendingTrackedChanges()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (_, companyId) = await SeedEmployerAsync(fx, "hr@example.com");
        var (appId, candidateUserId, _) = await SeedApplicationAsync(fx, companyId, status: ApplicationStatus.Pending);
        var interviewId = await SeedInterviewAsync(fx, appId, InterviewStatus.Scheduled, revision: 0);

        var trackedApp = await fx.Db.Applications.SingleAsync(application => application.Id == appId);
        var trackedInterview = await fx.Db.Interviews.SingleAsync(interview => interview.Id == interviewId);
        trackedInterview.Notes = "pending note";
        Assert.Equal(EntityState.Modified, fx.Db.Entry(trackedInterview).State);
        var addedNotification = new Notification
        {
            UserId = candidateUserId,
            Title = "pending",
            CreatedAt = DateTime.UtcNow
        };
        fx.Db.Notifications.Add(addedNotification);

        var repo = new ApplicantRepository(fx.Db);
        var fresh = await repo.GetOwnedForUpdateAsync(companyId, appId);

        // Unchanged tracked row: refreshed from the database, while pending
        // dependent changes on this context survive untouched.
        Assert.NotSame(trackedApp, fresh);
        Assert.Equal(ApplicationStatus.Pending, fresh!.CurrentStatus);
        Assert.Equal(EntityState.Modified, fx.Db.Entry(trackedInterview).State);
        Assert.Equal("pending note", trackedInterview.Notes);
        Assert.Equal(EntityState.Added, fx.Db.Entry(addedNotification).State);

        // A tracked row with its own pending change is never detached/discarded.
        fresh.CoverLetter = "pending cover";
        Assert.Equal(EntityState.Modified, fx.Db.Entry(fresh).State);
        var again = await repo.GetOwnedForUpdateAsync(companyId, appId);

        Assert.Same(fresh, again);
        Assert.Equal("pending cover", again!.CoverLetter);
        Assert.Equal(EntityState.Modified, fx.Db.Entry(again).State);
        Assert.Equal(EntityState.Modified, fx.Db.Entry(trackedInterview).State);
        Assert.Equal(EntityState.Added, fx.Db.Entry(addedNotification).State);
    }

    /// <summary>
    /// Fires the winner once when the loser's write transaction starts —
    /// after the loser's selection read (now outside that transaction) but
    /// before its application-row lock executes. The winner commits on a
    /// separate context over the same named shared-cache database; firing at
    /// transaction start (not mid-transaction) is required on SQLite, where
    /// the loser's open transaction already holds the write lock.
    /// </summary>
    private sealed class ExternalWinnerAtTransactionStartInterceptor(Func<Task> winner) : DbTransactionInterceptor
    {
        private int armed;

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
                await winner();
                ExternalWrites++;
            }

            return result;
        }
    }

    [Fact]
    public async Task RejectApplication_FromInterviewing_CancelsScheduledInterviewsAndPreservesCompleted()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (owner, companyId) = await SeedEmployerAsync(fx, "hr@example.com");
        var (appId, candidateUserId, _) = await SeedApplicationAsync(
            fx, companyId, status: ApplicationStatus.Interviewing);
        var scheduledId = await SeedInterviewAsync(fx, appId, InterviewStatus.Scheduled, revision: 0);
        var completedId = await SeedInterviewAsync(fx, appId, InterviewStatus.Completed, revision: 3);
        var cancelledId = await SeedInterviewAsync(fx, appId, InterviewStatus.Cancelled, revision: 2);
        Detach(fx);

        var result = await Applicants(fx).UpdateStatusAsync(owner, appId, new UpdateStatusRequest
        {
            Status = ApplicationStatus.Rejected,
            Notes = "Not a fit"
        });

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal(ApplicationStatus.Rejected, result.Data!.CurrentStatus);
        var interviews = await fx.Db.Interviews.AsNoTracking().ToDictionaryAsync(row => row.Id);
        Assert.Equal(InterviewStatus.Cancelled, interviews[scheduledId].Status);
        Assert.Equal(1L, interviews[scheduledId].Revision);
        Assert.Equal(InterviewStatus.Completed, interviews[completedId].Status);
        Assert.Equal(3L, interviews[completedId].Revision);
        Assert.Equal(InterviewStatus.Cancelled, interviews[cancelledId].Status);
        Assert.Equal(2L, interviews[cancelledId].Revision);
        var history = await fx.Db.ApplicationStatusHistories.AsNoTracking()
            .SingleAsync(entry => entry.ApplicationId == appId);
        Assert.Equal(ApplicationStatus.Rejected, history.Status);
        var notification = Assert.Single(fx.Db.Notifications.AsNoTracking());
        Assert.Equal(candidateUserId, notification.UserId);
        Assert.Equal(NotificationKinds.ApplicationStatusChanged, notification.Kind);
    }

    [Fact]
    public async Task RejectApplication_PreservesPendingModifiedCompletedInterviewOnSameContext()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (owner, companyId) = await SeedEmployerAsync(fx, "hr@example.com");
        var (appId, _, _) = await SeedApplicationAsync(fx, companyId, status: ApplicationStatus.Interviewing);
        var scheduledId = await SeedInterviewAsync(fx, appId, InterviewStatus.Scheduled, revision: 0);
        var completedId = await SeedInterviewAsync(fx, appId, InterviewStatus.Completed, revision: 3);

        // Pending (unsaved) modification on this same context: the rejection's
        // bulk cancellation must not detach/discard it — the row in the
        // database was Completed, untouched by the bulk update.
        var trackedCompleted = await fx.Db.Interviews.SingleAsync(interview => interview.Id == completedId);
        trackedCompleted.Notes = "pending note";
        Assert.Equal(EntityState.Modified, fx.Db.Entry(trackedCompleted).State);

        var result = await Applicants(fx).UpdateStatusAsync(owner, appId, new UpdateStatusRequest
        {
            Status = ApplicationStatus.Rejected,
            Notes = "Not a fit"
        });

        Assert.True(result.Success, string.Join("; ", result.Errors));
        var interviews = await fx.Db.Interviews.AsNoTracking().ToDictionaryAsync(row => row.Id);
        Assert.Equal(InterviewStatus.Cancelled, interviews[scheduledId].Status);
        Assert.Equal(1L, interviews[scheduledId].Revision);
        Assert.Equal(InterviewStatus.Completed, interviews[completedId].Status);
        Assert.Equal(3L, interviews[completedId].Revision);
        Assert.Equal("pending note", interviews[completedId].Notes);
    }

    // 2.3.5 notify applicant -------------------------------------------------

    [Fact]
    public async Task Notify_CreatesNotificationForCandidate()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (owner, companyId) = await SeedEmployerAsync(fx, "hr@example.com");
        var (appId, candidateUserId, _) = await SeedApplicationAsync(fx, companyId);
        Detach(fx);

        var result = await Notifier(fx).NotifyAsync(owner, appId, new SendNotificationRequest
        {
            Title = "Next steps",
            Content = "We will contact you soon."
        });

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal(candidateUserId, result.Data!.UserId);
        Assert.Equal("Next steps", result.Data.Title);
        Assert.False(result.Data.IsRead);
        Assert.Single(fx.Db.Notifications);
    }

    [Fact]
    public async Task Notify_BlankTitle_Validation()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (owner, companyId) = await SeedEmployerAsync(fx, "hr@example.com");
        var (appId, _, _) = await SeedApplicationAsync(fx, companyId);
        Detach(fx);

        var result = await Notifier(fx).NotifyAsync(owner, appId, new SendNotificationRequest { Title = "   " });

        Assert.False(result.Success);
        Assert.Equal(ServiceErrorType.Validation, result.ErrorType);
        Assert.Empty(fx.Db.Notifications);
    }

    [Fact]
    public async Task Notify_ForeignApplication_NotFound()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (owner, _) = await SeedEmployerAsync(fx, "hr@example.com");
        var (_, otherCompany) = await SeedEmployerAsync(fx, "other@example.com");
        var (foreignAppId, _, _) = await SeedApplicationAsync(fx, otherCompany);
        Detach(fx);

        var result = await Notifier(fx).NotifyAsync(owner, foreignAppId, new SendNotificationRequest { Title = "Hi" });

        Assert.False(result.Success);
        Assert.Equal(ServiceErrorType.NotFound, result.ErrorType);
    }

    [Fact]
    public async Task UpdateCompletedInterview_ToCancelled_ReturnsConflictAndKeepsCompleted()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (owner, companyId) = await SeedEmployerAsync(fx, "hr@example.com");
        var (appId, _, _) = await SeedApplicationAsync(fx, companyId);
        var interviewId = await SeedInterviewAsync(fx, appId, InterviewStatus.Completed);
        Detach(fx);

        var updated = await Interviews(fx).UpdateAsync(owner, interviewId, new UpdateInterviewRequest { Status = InterviewStatus.Cancelled });
        var cancelled = await Interviews(fx).CancelAsync(owner, interviewId);

        Assert.False(updated.Success);
        Assert.Equal(ServiceErrorType.Conflict, updated.ErrorType);
        Assert.False(cancelled.Success);
        Assert.Equal(ServiceErrorType.Conflict, cancelled.ErrorType);
        Assert.Equal(InterviewStatus.Completed, fx.Db.Interviews.AsNoTracking().Single(i => i.Id == interviewId).Status);
        Assert.Empty(fx.Db.Notifications.AsNoTracking());
    }

    [Fact]
    public async Task UpdateCancelledInterview_ToScheduled_ReturnsConflict()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (owner, companyId) = await SeedEmployerAsync(fx, "hr@example.com");
        var (appId, _, _) = await SeedApplicationAsync(fx, companyId);
        var interviewId = await SeedInterviewAsync(fx, appId, InterviewStatus.Cancelled);
        Detach(fx);

        var updated = await Interviews(fx).UpdateAsync(owner, interviewId, new UpdateInterviewRequest { Status = InterviewStatus.Scheduled });

        Assert.False(updated.Success);
        Assert.Equal(ServiceErrorType.Conflict, updated.ErrorType);
        Assert.Equal(InterviewStatus.Cancelled, fx.Db.Interviews.AsNoTracking().Single(i => i.Id == interviewId).Status);
        Assert.Empty(fx.Db.Notifications.AsNoTracking());
    }

    [Fact]
    public async Task CreateInterview_DuplicateRoundOrSameTime_ReturnsConflict()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (owner, companyId) = await SeedEmployerAsync(fx, "hr@example.com");
        var (appId, _, _) = await SeedApplicationAsync(fx, companyId);
        Detach(fx);
        var svc = Interviews(fx);
        var when = DateTime.UtcNow.AddDays(2);
        var first = await svc.CreateAsync(owner, appId, new CreateInterviewRequest { Round = 1, InterviewDate = when, InterviewType = InterviewType.Online });
        Assert.True(first.Success, string.Join("; ", first.Errors));

        var sameRound = await svc.CreateAsync(owner, appId, new CreateInterviewRequest { Round = 1, InterviewDate = when.AddDays(1), InterviewType = InterviewType.Online });
        var sameTime = await svc.CreateAsync(owner, appId, new CreateInterviewRequest { Round = 2, InterviewDate = when, InterviewType = InterviewType.Online });

        Assert.False(sameRound.Success);
        Assert.Equal(ServiceErrorType.Conflict, sameRound.ErrorType);
        Assert.False(sameTime.Success);
        Assert.Equal(ServiceErrorType.Conflict, sameTime.ErrorType);
        Assert.Equal(1, fx.Db.Interviews.AsNoTracking().Count(i => i.ApplicationId == appId));
    }

    [Fact]
    public async Task CreateAndUpdateInterview_OverlongFields_ReturnValidation()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (owner, companyId) = await SeedEmployerAsync(fx, "hr@example.com");
        var (appId, _, _) = await SeedApplicationAsync(fx, companyId);
        Detach(fx);

        var created = await Interviews(fx).CreateAsync(owner, appId, new CreateInterviewRequest
        {
            Round = 1,
            InterviewDate = DateTime.UtcNow.AddDays(2),
            InterviewType = InterviewType.Online,
            Notes = new string('x', 2001)
        });
        Assert.False(created.Success);
        Assert.Equal(ServiceErrorType.Validation, created.ErrorType);

        var interviewId = await SeedInterviewAsync(fx, appId, InterviewStatus.Scheduled);
        Detach(fx);
        var updated = await Interviews(fx).UpdateAsync(owner, interviewId, new UpdateInterviewRequest { LocationOrLink = new string('y', 2049) });
        Assert.False(updated.Success);
        Assert.Equal(ServiceErrorType.Validation, updated.ErrorType);
    }

    [Fact]
    public async Task UpdateInterview_OntoDuplicateRound_ReturnsConflict()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (owner, companyId) = await SeedEmployerAsync(fx, "hr@example.com");
        var (appId, _, _) = await SeedApplicationAsync(fx, companyId);
        var first = new Interview
        {
            ApplicationId = appId,
            Round = 1,
            InterviewDate = DateTime.UtcNow.AddDays(2),
            InterviewType = InterviewType.Online,
            LocationOrLink = "https://meet.example/1",
            Status = InterviewStatus.Scheduled,
            Revision = 0
        };
        var second = new Interview
        {
            ApplicationId = appId,
            Round = 2,
            InterviewDate = DateTime.UtcNow.AddDays(3),
            InterviewType = InterviewType.Online,
            LocationOrLink = "https://meet.example/2",
            Status = InterviewStatus.Scheduled,
            Revision = 0
        };
        fx.Db.Interviews.AddRange(first, second);
        await fx.Db.SaveChangesAsync();
        Detach(fx);

        var result = await Interviews(fx).UpdateAsync(owner, second.Id, new UpdateInterviewRequest { Round = 1 });

        Assert.False(result.Success);
        Assert.Equal(ServiceErrorType.Conflict, result.ErrorType);
        Assert.Equal(2, fx.Db.Interviews.AsNoTracking().Single(i => i.Id == second.Id).Round);
        Assert.Empty(fx.Db.Notifications.AsNoTracking());
    }
}
