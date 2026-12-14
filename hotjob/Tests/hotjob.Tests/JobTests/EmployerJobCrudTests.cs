using System.Data.Common;
using hotjob.Data;
using hotjob.DTOs.Job;
using hotjob.Models;
using hotjob.Models.Application;
using hotjob.Models.Job;
using hotjob.Models.ML;
using hotjob.Models.Users;
using hotjob.Repositories.Job;
using hotjob.Services.Common;
using hotjob.Services.Billing;
using hotjob.Services.Job;
using hotjob.Services.Notifications;
using hotjob.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;

namespace hotjob.Tests.JobTests;

/// <summary>Employer job posting CRUD over the real service + repository (SQLite in-memory).</summary>
public sealed class EmployerJobCrudTests
{
    private static JobService CreateService(
        TestFixture fx,
        TimeProvider? clock = null,
        INotificationBroadcaster? broadcaster = null) =>
        new(
            fx.Db,
            new JobPostingRepository(fx.Db),
            new EntitlementService(fx.Db, TimeProvider.System),
            new StubJobAlertService(),
            NullLogger<JobService>.Instance,
            clock ?? TimeProvider.System,
            broadcaster);

    private static async Task<(string UserId, int SkillId, int CategoryId)> SeedEmployerAsync(
        TestFixture fx, string email = "owner@example.com")
    {
        var user = await fx.SeedUserAsync(email, "Str0ng!Pass1", AppRoles.Employer);
        var company = new CompanyProfile { CompanyName = $"Co {Guid.NewGuid():N}", Status = CompanyStatus.Approved };
        fx.Db.CompanyProfiles.Add(company);
        await fx.Db.SaveChangesAsync();
        fx.Db.Employers.Add(new Employer
        {
            UserId = user.Id,
            CompanyProfileId = company.Id,
            FullName = "Owner",
            IsOwner = true,
            MembershipStatus = MembershipStatus.Active
        });
        var skill = new Skill { Name = $"C# {Guid.NewGuid():N}", Category = "Backend" };
        fx.Db.Skills.Add(skill);
        var category = new JobCategory { Name = $"Backend {Guid.NewGuid():N}" };
        fx.Db.JobCategories.Add(category);
        await fx.Db.SaveChangesAsync();
        return (user.Id, skill.Id, category.Id);
    }

    private static CreateJobRequest NewRequest(int skillId, int categoryId, JobStatus? status = null) => new()
    {
        Title = "Senior .NET Developer",
        Description = "Build things.",
        SalaryMin = 1000,
        SalaryMax = 2000,
        ExperienceRequired = 3,
        JobType = JobType.FullTime,
        Status = status,
        Skills = new List<JobSkillInput> { new() { SkillId = skillId, ImportanceWeight = 7 } },
        CategoryIds = new List<int> { categoryId }
    };

    [Fact]
    public async Task Create_Get_Update_Roundtrip()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (userId, skillId, categoryId) = await SeedEmployerAsync(fx);
        var svc = CreateService(fx);

        var created = await svc.CreateAsync(userId, NewRequest(skillId, categoryId));
        Assert.True(created.Success, string.Join("; ", created.Errors));
        Assert.True(created.Data!.Id > 0);
        Assert.Equal(JobStatus.Draft, created.Data.Status);
        Assert.Single(created.Data.Skills);
        Assert.Single(created.Data.Categories);

        var fetched = await svc.GetAsync(userId, created.Data.Id);
        Assert.True(fetched.Success, string.Join("; ", fetched.Errors));
        Assert.Equal("Senior .NET Developer", fetched.Data!.Title);

        var update = new UpdateJobRequest
        {
            Title = "Lead .NET Developer",
            Description = "Build things.",
            SalaryMin = 1000,
            SalaryMax = 3000,
            ExperienceRequired = 3,
            JobType = JobType.FullTime,
            Status = JobStatus.Published,
            Skills = new List<JobSkillInput> { new() { SkillId = skillId, ImportanceWeight = 7 } },
            CategoryIds = new List<int> { categoryId }
        };
        var updated = await svc.UpdateAsync(userId, created.Data.Id, update);
        Assert.True(updated.Success, string.Join("; ", updated.Errors));
        Assert.Equal("Lead .NET Developer", updated.Data!.Title);
        Assert.Equal(JobStatus.PendingApproval, updated.Data.Status);
        Assert.Equal(3000m, updated.Data.SalaryMax);

        await fx.ApproveJobAsync(created.Data.Id);
        var published = await svc.UpdateAsync(userId, created.Data.Id, update);
        Assert.True(published.Success, string.Join("; ", published.Errors));
        Assert.Equal(JobStatus.Published, published.Data!.Status);
    }

    [Fact]
    public async Task CreateAndUpdate_UseInjectedClock_ForSubmissionStampAndExpiryValidation()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (userId, skillId, categoryId) = await SeedEmployerAsync(fx);
        var fakeStart = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var clock = new FakeTimeProvider(fakeStart);
        var svc = CreateService(fx, clock);
        // Expiry is in the future for the fake clock but in the past for the real
        // clock, so success proves validation read the injected clock.
        var request = NewRequest(skillId, categoryId, JobStatus.Published);
        request.ExpiryDate = new DateTime(2026, 6, 1);

        var created = await svc.CreateAsync(userId, request);

        Assert.True(created.Success, string.Join("; ", created.Errors));
        Assert.Equal(JobStatus.PendingApproval, created.Data!.Status);
        var stored = await fx.Db.JobPostings.AsNoTracking().SingleAsync(j => j.Id == created.Data.Id);
        Assert.Equal(fakeStart.UtcDateTime, stored.SubmittedForApprovalAt);

        clock.Advance(TimeSpan.FromDays(1));
        var update = new UpdateJobRequest
        {
            Title = request.Title,
            Description = request.Description,
            SalaryMin = request.SalaryMin,
            SalaryMax = request.SalaryMax,
            ExperienceRequired = request.ExperienceRequired,
            JobType = request.JobType,
            ExpiryDate = request.ExpiryDate,
            Status = JobStatus.Published,
            Skills = request.Skills,
            CategoryIds = request.CategoryIds
        };
        var updated = await svc.UpdateAsync(userId, created.Data.Id, update);

        Assert.True(updated.Success, string.Join("; ", updated.Errors));
        stored = await fx.Db.JobPostings.AsNoTracking().SingleAsync(j => j.Id == created.Data.Id);
        Assert.Equal(fakeStart.AddDays(1).UtcDateTime, stored.SubmittedForApprovalAt);
    }

    [Fact]
    public async Task Delete_Draft_RemovesRow()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (userId, skillId, categoryId) = await SeedEmployerAsync(fx);
        var svc = CreateService(fx);
        var created = await svc.CreateAsync(userId, NewRequest(skillId, categoryId));

        var deleted = await svc.DeleteOrCloseAsync(userId, created.Data!.Id);

        Assert.True(deleted.Success, string.Join("; ", deleted.Errors));
        Assert.False(deleted.Data!.Closed);
        var afterDelete = await svc.GetAsync(userId, created.Data.Id);
        Assert.False(afterDelete.Success);
        Assert.Equal(ServiceErrorType.NotFound, afterDelete.ErrorType);
    }

    [Fact]
    public async Task Delete_Draft_WhenSaveFails_UnrelatedSaveDoesNotFlushTrackedDependents()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (userId, skillId, categoryId) = await SeedEmployerAsync(fx);
        fx.Db.ChangeTracker.Clear();

        // Same scoped context for create + failed delete: tracked JobSkills/mappings
        // are marked Deleted by Remove(job); the catch must detach the whole graph.
        var interceptor = new FailFirstJobDeleteInterceptor();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(fx.Connection)
            .AddInterceptors(interceptor)
            .Options;
        await using var db = new ApplicationDbContext(options);
        var svc = new JobService(
            db,
            new JobPostingRepository(db),
            new EntitlementService(db, TimeProvider.System),
            new StubJobAlertService(),
            NullLogger<JobService>.Instance,
            TimeProvider.System);
        var created = await svc.CreateAsync(userId, NewRequest(skillId, categoryId));
        Assert.True(created.Success, string.Join("; ", created.Errors));
        var jobId = created.Data!.Id;

        // EF's reader batch wraps the interceptor throw; any exception proves the save failed.
        await Assert.ThrowsAnyAsync<Exception>(() => svc.DeleteOrCloseAsync(userId, jobId));

        // Same context: an unrelated save must not flush the pending dependent deletes.
        db.Notifications.Add(new Notification
        {
            UserId = userId,
            Title = "Unrelated",
            Content = "Unrelated save.",
            Kind = "test",
            CreatedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync();

        fx.Db.ChangeTracker.Clear();
        Assert.Equal(1, await fx.Db.JobPostings.AsNoTracking().CountAsync(posting => posting.Id == jobId));
        Assert.Equal([skillId], await fx.Db.JobSkills.AsNoTracking()
            .Where(skill => skill.JobPostingId == jobId).Select(skill => skill.SkillId).ToListAsync());
        Assert.Equal([categoryId], await fx.Db.JobCategoryMappings.AsNoTracking()
            .Where(mapping => mapping.JobPostingId == jobId).Select(mapping => mapping.JobCategoryId).ToListAsync());
        Assert.Equal(1, await fx.Db.Notifications.AsNoTracking().CountAsync());

        // Retry on the same context now deletes the draft exactly once.
        var retry = await svc.DeleteOrCloseAsync(userId, jobId);
        Assert.True(retry.Success, string.Join("; ", retry.Errors));
        Assert.Equal(0, await fx.Db.JobPostings.AsNoTracking().CountAsync(posting => posting.Id == jobId));
        Assert.Equal(0, await fx.Db.JobSkills.AsNoTracking().CountAsync(skill => skill.JobPostingId == jobId));
    }

    [Fact]
    public async Task Delete_Published_ClosesInsteadOfRemoving()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (userId, skillId, categoryId) = await SeedEmployerAsync(fx);
        var svc = CreateService(fx);
        var created = await svc.CreateAsync(userId, NewRequest(skillId, categoryId, JobStatus.Published));

        var closed = await svc.DeleteOrCloseAsync(userId, created.Data!.Id);

        Assert.True(closed.Success, string.Join("; ", closed.Errors));
        Assert.True(closed.Data!.Closed);
        Assert.Equal(JobStatus.Closed, closed.Data.Status);
        var stillThere = await svc.GetAsync(userId, created.Data.Id);
        Assert.True(stillThere.Success);
        Assert.Equal(JobStatus.Closed, stillThere.Data!.Status);
    }


    [Fact]
    public async Task Delete_Published_NotifiesCandidatesForOpenApplications()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (userId, skillId, categoryId) = await SeedEmployerAsync(fx);
        var svc = CreateService(fx);
        var created = await svc.CreateAsync(userId, NewRequest(skillId, categoryId, JobStatus.Published));
        Assert.True(created.Success, string.Join("; ", created.Errors));
        var posting = (await fx.Db.JobPostings.FindAsync(created.Data!.Id))!;
        var (pendingCandidate, pendingResume) = await MatchTestData.CreateCandidateAsync(fx, "close-pending@example.com");
        var (interviewCandidate, interviewResume) = await MatchTestData.CreateCandidateAsync(fx, "close-interview@example.com");
        var (rejectedCandidate, rejectedResume) = await MatchTestData.CreateCandidateAsync(fx, "close-rejected@example.com");
        await MatchTestData.CreateApplicationAsync(fx, posting, pendingResume, pendingCandidate, ApplicationStatus.Pending);
        await MatchTestData.CreateApplicationAsync(fx, posting, interviewResume, interviewCandidate, ApplicationStatus.Interviewing);
        await MatchTestData.CreateApplicationAsync(fx, posting, rejectedResume, rejectedCandidate, ApplicationStatus.Rejected);

        var closed = await svc.DeleteOrCloseAsync(userId, created.Data.Id);

        Assert.True(closed.Success, string.Join("; ", closed.Errors));
        var notifications = await fx.Db.Notifications.OrderBy(note => note.UserId).ToListAsync();
        Assert.Equal(2, notifications.Count);
        Assert.All(notifications, note =>
        {
            Assert.Equal("Application closed", note.Title);
            Assert.Contains("Job closed", note.Content);
        });
        Assert.Equal(3, await fx.Db.Applications.CountAsync(app =>
            app.JobPostingId == created.Data.Id && app.CurrentStatus == ApplicationStatus.Rejected));
    }

    [Fact]
    public async Task Update_PublishedJobWithApplications_CannotGoBackToDraft()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (userId, skillId, categoryId) = await SeedEmployerAsync(fx);
        var svc = CreateService(fx);
        var jobId = await CreatePublishedJobAsync(fx, svc, userId, skillId, categoryId);
        var applicationId = await AddApplicantAsync(fx, jobId);

        var result = await svc.UpdateAsync(userId, jobId, UpdateRequest(skillId, categoryId, JobStatus.Draft));

        Assert.False(result.Success);
        Assert.Equal(ServiceErrorType.Conflict, result.ErrorType);
        Assert.Equal(JobStatus.Published, await StoredStatusAsync(fx, jobId));
        Assert.True(await fx.Db.Applications.AsNoTracking().AnyAsync(a => a.Id == applicationId));
    }

    [Fact]
    public async Task Update_PublishedJobWithoutApplications_CanGoBackToDraft()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (userId, skillId, categoryId) = await SeedEmployerAsync(fx);
        var svc = CreateService(fx);
        var jobId = await CreatePublishedJobAsync(fx, svc, userId, skillId, categoryId);

        var result = await svc.UpdateAsync(userId, jobId, UpdateRequest(skillId, categoryId, JobStatus.Draft));

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal(JobStatus.Draft, result.Data!.Status);
    }

    [Fact]
    public async Task Update_ClosedJobWithApplications_CannotReopenAsDraft()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (userId, skillId, categoryId) = await SeedEmployerAsync(fx);
        var svc = CreateService(fx);
        var jobId = await CreatePublishedJobAsync(fx, svc, userId, skillId, categoryId);
        await AddApplicantAsync(fx, jobId);
        Assert.True((await svc.DeleteOrCloseAsync(userId, jobId)).Data!.Closed);

        var result = await svc.UpdateAsync(userId, jobId, UpdateRequest(skillId, categoryId, JobStatus.Draft));

        Assert.False(result.Success);
        Assert.Equal(ServiceErrorType.Conflict, result.ErrorType);
        Assert.Equal(JobStatus.Closed, await StoredStatusAsync(fx, jobId));
    }

    [Fact]
    public async Task Delete_DraftWithApplications_ClosesAndKeepsApplications()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (userId, skillId, categoryId) = await SeedEmployerAsync(fx);
        var svc = CreateService(fx);
        var created = await svc.CreateAsync(userId, NewRequest(skillId, categoryId));
        // A draft that already has an applicant: data from before such moves were blocked.
        var applicationId = await AddApplicantAsync(fx, created.Data!.Id);

        var result = await svc.DeleteOrCloseAsync(userId, created.Data.Id);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.True(result.Data!.Closed);
        Assert.Equal(JobStatus.Closed, result.Data.Status);
        Assert.Equal(JobStatus.Closed, await StoredStatusAsync(fx, created.Data.Id));
        var application = await fx.Db.Applications.AsNoTracking().SingleAsync(a => a.Id == applicationId);
        Assert.Equal(ApplicationStatus.Rejected, application.CurrentStatus);
        Assert.True(await fx.Db.ApplicationStatusHistories.AsNoTracking()
            .AnyAsync(h => h.ApplicationId == applicationId && h.Status == ApplicationStatus.Rejected));
    }

    private static UpdateJobRequest UpdateRequest(int skillId, int categoryId, JobStatus status) => new()
    {
        Title = "Senior .NET Developer",
        Description = "Build things.",
        SalaryMin = 1000,
        SalaryMax = 2000,
        ExperienceRequired = 3,
        JobType = JobType.FullTime,
        Status = status,
        Skills = new List<JobSkillInput> { new() { SkillId = skillId, ImportanceWeight = 7 } },
        CategoryIds = new List<int> { categoryId }
    };

    /// <summary>Create → admin approval → publish, the only way a job goes live.</summary>
    private static async Task<int> CreatePublishedJobAsync(
        TestFixture fx, JobService svc, string userId, int skillId, int categoryId)
    {
        var created = await svc.CreateAsync(userId, NewRequest(skillId, categoryId, JobStatus.Published));
        Assert.True(created.Success, string.Join("; ", created.Errors));
        await fx.ApproveJobAsync(created.Data!.Id);
        var published = await svc.UpdateAsync(userId, created.Data.Id, UpdateRequest(skillId, categoryId, JobStatus.Published));
        Assert.True(published.Success, string.Join("; ", published.Errors));
        Assert.Equal(JobStatus.Published, published.Data!.Status);
        return created.Data.Id;
    }

    private static async Task<int> AddApplicantAsync(TestFixture fx, int jobId)
    {
        var (candidate, resume) = await MatchTestData.CreateCandidateAsync(fx, $"cand-{Guid.NewGuid():N}@example.com");
        var job = await fx.Db.JobPostings.SingleAsync(j => j.Id == jobId);
        var application = await MatchTestData.CreateApplicationAsync(fx, job, resume, candidate, ApplicationStatus.Pending);
        return application.Id;
    }

    private static Task<JobStatus> StoredStatusAsync(TestFixture fx, int jobId) =>
        fx.Db.JobPostings.AsNoTracking().Where(j => j.Id == jobId).Select(j => j.Status).SingleAsync();

    [Fact]
    public async Task Create_Unauthorized_WhenNoActiveEmployer()
    {
        await using var fx = await TestFixture.CreateAsync();
        var stranger = await fx.SeedUserAsync("stranger@example.com");
        var svc = CreateService(fx);

        var result = await svc.CreateAsync(stranger.Id, NewRequest(1, 1));

        Assert.False(result.Success);
        Assert.Equal(ServiceErrorType.Unauthorized, result.ErrorType);
    }

    [Fact]
    public async Task JobService_RequiresRegisteredTimeProvider()
    {
        await using var fx = await TestFixture.CreateAsync();

        Assert.Throws<ArgumentNullException>(() => new JobService(
            fx.Db,
            new JobPostingRepository(fx.Db),
            new EntitlementService(fx.Db, TimeProvider.System),
            new StubJobAlertService(),
            NullLogger<JobService>.Instance,
            null!,
            null));
    }

    [Fact]
    public async Task Delete_Published_UsesRegisteredClockAndBroadcastsOncePerCandidate()
    {
        await using var fx = await TestFixture.CreateAsync();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 26, 9, 0, 0, TimeSpan.Zero));
        var broadcaster = new RecordingBroadcaster();
        var (userId, skillId, categoryId) = await SeedEmployerAsync(fx);
        var svc = CreateService(fx, clock, broadcaster);
        var created = await svc.CreateAsync(userId, NewRequest(skillId, categoryId, JobStatus.Published));
        Assert.True(created.Success, string.Join("; ", created.Errors));
        var posting = (await fx.Db.JobPostings.FindAsync(created.Data!.Id))!;
        var (candidate, resume) = await MatchTestData.CreateCandidateAsync(fx, "clock-close@example.com");
        await MatchTestData.CreateApplicationAsync(fx, posting, resume, candidate, ApplicationStatus.Pending);

        var closed = await svc.DeleteOrCloseAsync(userId, created.Data.Id);

        Assert.True(closed.Success, string.Join("; ", closed.Errors));
        var note = Assert.Single(fx.Db.Notifications);
        Assert.Equal(clock.GetUtcNow().UtcDateTime, note.CreatedAt);
        Assert.Equal(clock.GetUtcNow().UtcDateTime, Assert.Single(fx.Db.ApplicationStatusHistories).ChangedAt);
        Assert.Equal(candidate.UserId, Assert.Single(broadcaster.UserIds));
    }

    [Theory]
    [InlineData(JobStatus.Closed)]
    [InlineData(JobStatus.Rejected)]
    [InlineData(JobStatus.Expired)]
    public async Task AssignSkillsAndCategories_OnTerminalJob_AreValidationErrors(JobStatus status)
    {
        await using var fx = await TestFixture.CreateAsync();
        var (userId, skillId, categoryId) = await SeedEmployerAsync(fx);
        var otherSkill = new Skill { Name = $"SQL {Guid.NewGuid():N}", Category = "Backend" };
        var otherCategory = new JobCategory { Name = $"Data {Guid.NewGuid():N}" };
        fx.Db.Skills.Add(otherSkill);
        fx.Db.JobCategories.Add(otherCategory);
        await fx.Db.SaveChangesAsync();
        var svc = CreateService(fx);
        var created = await svc.CreateAsync(userId, NewRequest(skillId, categoryId));
        Assert.True(created.Success, string.Join("; ", created.Errors));
        var jobId = created.Data!.Id;
        await fx.Db.JobPostings.Where(job => job.Id == jobId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(job => job.Status, status));
        fx.Db.ChangeTracker.Clear();

        var skills = await svc.AssignSkillsAsync(userId, jobId,
            new AssignSkillsRequest { Skills = [new JobSkillInput { SkillId = otherSkill.Id, ImportanceWeight = 7 }] });
        var categories = await svc.AssignCategoriesAsync(userId, jobId,
            new AssignCategoriesRequest { CategoryIds = [otherCategory.Id] });

        foreach (var result in new[] { skills, categories })
        {
            Assert.False(result.Success);
            Assert.Equal(ServiceErrorType.Validation, result.ErrorType);
            Assert.Contains(status.ToString(), string.Join("; ", result.Errors));
        }
        fx.Db.ChangeTracker.Clear();
        var stored = await fx.Db.JobPostings.AsNoTracking()
            .Include(job => job.JobSkills).Include(job => job.CategoryMappings)
            .SingleAsync(job => job.Id == jobId);
        Assert.Equal([skillId], stored.JobSkills.Select(skill => skill.SkillId).ToArray());
        Assert.Equal([categoryId], stored.CategoryMappings.Select(mapping => mapping.JobCategoryId).ToArray());
    }

    [Fact]
    public async Task AssignSkillsAndCategories_OnPublishedJob_RemainEditable()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (userId, skillId, categoryId) = await SeedEmployerAsync(fx);
        var otherSkill = new Skill { Name = $"SQL {Guid.NewGuid():N}", Category = "Backend" };
        var otherCategory = new JobCategory { Name = $"Data {Guid.NewGuid():N}" };
        fx.Db.Skills.Add(otherSkill);
        fx.Db.JobCategories.Add(otherCategory);
        await fx.Db.SaveChangesAsync();
        var svc = CreateService(fx);
        var created = await svc.CreateAsync(userId, NewRequest(skillId, categoryId));
        Assert.True(created.Success, string.Join("; ", created.Errors));
        var jobId = created.Data!.Id;
        await fx.Db.JobPostings.Where(job => job.Id == jobId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(job => job.Status, JobStatus.Published));
        fx.Db.ChangeTracker.Clear();

        var skills = await svc.AssignSkillsAsync(userId, jobId,
            new AssignSkillsRequest { Skills = [new JobSkillInput { SkillId = otherSkill.Id, ImportanceWeight = 7 }] });
        var categories = await svc.AssignCategoriesAsync(userId, jobId,
            new AssignCategoriesRequest { CategoryIds = [otherCategory.Id] });

        Assert.True(skills.Success, string.Join("; ", skills.Errors));
        Assert.True(categories.Success, string.Join("; ", categories.Errors));
        Assert.Equal(JobStatus.Published, skills.Data!.Status);
        Assert.Contains(otherSkill.Id, skills.Data.Skills.Select(skill => skill.SkillId));
        Assert.Contains(otherCategory.Id, categories.Data!.Categories.Select(category => category.Id));
    }

    [Fact]
    public async Task AssignSkills_WhenJobClosesAfterThePreCheck_RejectsInsideTheTransaction()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (userId, skillId, categoryId) = await SeedEmployerAsync(fx);
        var otherSkill = new Skill { Name = $"SQL {Guid.NewGuid():N}", Category = "Backend" };
        fx.Db.Skills.Add(otherSkill);
        await fx.Db.SaveChangesAsync();
        var svc = CreateService(fx);
        var created = await svc.CreateAsync(userId, NewRequest(skillId, categoryId));
        Assert.True(created.Success, string.Join("; ", created.Errors));
        var jobId = created.Data!.Id;
        fx.Db.ChangeTracker.Clear();

        // Flip the job to Closed inside the assign transaction (on the job-row lock write),
        // after the service's pre-transaction check has already seen it as Draft.
        var flip = new FlipJobToClosedOnLockInterceptor(jobId);
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(fx.Connection)
            .AddInterceptors(flip)
            .Options;
        await using var db = new ApplicationDbContext(options);
        var racingSvc = new JobService(
            db,
            new JobPostingRepository(db),
            new EntitlementService(db, TimeProvider.System),
            new StubJobAlertService(),
            NullLogger<JobService>.Instance,
            TimeProvider.System);

        var result = await racingSvc.AssignSkillsAsync(
            userId,
            jobId,
            new AssignSkillsRequest { Skills = [new JobSkillInput { SkillId = otherSkill.Id, ImportanceWeight = 7 }] });

        Assert.True(flip.Flipped);
        Assert.False(result.Success);
        Assert.Equal(ServiceErrorType.Validation, result.ErrorType);
        Assert.Contains(JobStatus.Closed.ToString(), string.Join("; ", result.Errors));

        // The whole assign transaction rolled back, including the interceptor's flip.
        fx.Db.ChangeTracker.Clear();
        var stored = await fx.Db.JobPostings.AsNoTracking()
            .Include(job => job.JobSkills)
            .SingleAsync(job => job.Id == jobId);
        Assert.Equal(JobStatus.Draft, stored.Status);
        Assert.Equal([skillId], stored.JobSkills.Select(skill => skill.SkillId).ToArray());
    }

    // shortcut: file-backed SQLite serializes writers at database level rather than row
    // level (readers pass under RESERVED, the lock touch busy-waits), so this proves
    // committed-closer visibility but not MySQL row-lock waits; upgrade to a
    // two-connection MySQL race test when MySQL test infrastructure exists.
    [Theory]
    [InlineData("skills")]
    [InlineData("categories")]
    public async Task Assign_WhenRealCloseCommitsWhileWaitingForJobLock_RejectsAndKeepsClosed(string kind)
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"hotjob-assign-race-{Guid.NewGuid():N}.db");
        var connectionString = $"Data Source={dbPath}";
        var fx = await TestFixture.CreateAsync(sqliteConnectionString: connectionString);
        // WAL lets Assign's pre-transaction reads pass under the closer's write lock
        // (snapshot reads, one busy-waiting writer) so the lock-touch signal below is
        // reached; rollback-journal SQLite would block the reads themselves.
        await fx.Db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;");
        var (userId, skillId, categoryId) = await SeedEmployerAsync(fx);
        var otherSkill = new Skill { Name = $"SQL {Guid.NewGuid():N}", Category = "Backend" };
        var otherCategory = new JobCategory { Name = $"Data {Guid.NewGuid():N}" };
        fx.Db.Skills.Add(otherSkill);
        fx.Db.JobCategories.Add(otherCategory);
        await fx.Db.SaveChangesAsync();
        var svc = CreateService(fx);
        var created = await svc.CreateAsync(userId, NewRequest(skillId, categoryId));
        Assert.True(created.Success, string.Join("; ", created.Errors));
        var jobId = created.Data!.Id;
        await fx.Db.JobPostings.Where(job => job.Id == jobId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(job => job.Status, JobStatus.Published));
        fx.Db.ChangeTracker.Clear();

        // Real employer close on its own connection, gated right after its status CAS
        // executes: the CAS lock is held, the close transaction still uncommitted.
        var closeGate = new GateAfterJobCloseInterceptor();
        var closerOptions = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connectionString).AddInterceptors(closeGate).Options;
        await using var closerDb = new ApplicationDbContext(closerOptions);
        var closerSvc = new JobService(
            closerDb,
            new JobPostingRepository(closerDb),
            new EntitlementService(closerDb, TimeProvider.System),
            new StubJobAlertService(),
            NullLogger<JobService>.Instance,
            TimeProvider.System);
        var closeTask = Task.Run(() => closerSvc.DeleteOrCloseAsync(userId, jobId));
        await closeGate.Locked.Task.WaitAsync(TimeSpan.FromSeconds(30));

        // Assign on a second connection; the signal fires at its transaction start:
        // EF SQLite begins IMMEDIATE, so BEGIN is the first lock acquisition attempt
        // and blocks there on the closer's lock before the LockJobRow touch UPDATE
        // executes. Not a timer and not its pre-transaction reads (already passed).
        var attempt = new SignalOnAssignTransactionStartingInterceptor();
        var touchExecuted = new JobLockTouchExecutedRecorder();
        var assignOptions = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connectionString).AddInterceptors(attempt, touchExecuted).Options;
        await using var assignDb = new ApplicationDbContext(assignOptions);
        var assignSvc = new JobService(
            assignDb,
            new JobPostingRepository(assignDb),
            new EntitlementService(assignDb, TimeProvider.System),
            new StubJobAlertService(),
            NullLogger<JobService>.Instance,
            TimeProvider.System);
        var assignTask = Task.Run(() => kind == "skills"
            ? assignSvc.AssignSkillsAsync(userId, jobId,
                new AssignSkillsRequest { Skills = [new JobSkillInput { SkillId = otherSkill.Id, ImportanceWeight = 7 }] })
            : assignSvc.AssignCategoriesAsync(userId, jobId,
                new AssignCategoriesRequest { CategoryIds = [otherCategory.Id] }));
        await attempt.Attempted.Task.WaitAsync(TimeSpan.FromSeconds(30));
        closeGate.Release.TrySetResult();

        var closed = await closeTask.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(closed.Success, string.Join("; ", closed.Errors));
        Assert.True(closed.Data!.Closed);
        var result = await assignTask.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.False(result.Success);
        Assert.Equal(ServiceErrorType.Validation, result.ErrorType);
        Assert.Contains(JobStatus.Closed.ToString(), string.Join("; ", result.Errors));
        Assert.True(touchExecuted.Executed, "Assign never reached its LockJobRow touch; the Validation came from the pre-check, not the in-transaction recheck.");

        // The closer committed independently: the assign rollback must not undo it.
        fx.Db.ChangeTracker.Clear();
        var stored = await fx.Db.JobPostings.AsNoTracking()
            .Include(job => job.JobSkills).Include(job => job.CategoryMappings)
            .SingleAsync(job => job.Id == jobId);
        Assert.Equal(JobStatus.Closed, stored.Status);
        Assert.Equal([skillId], stored.JobSkills.Select(skill => skill.SkillId).ToArray());
        Assert.Equal([categoryId], stored.CategoryMappings.Select(mapping => mapping.JobCategoryId).ToArray());

        await fx.DisposeAsync();
        try { File.Delete(dbPath); } catch (IOException) { }
    }

[Fact]
    public async Task AssignSkills_WhenScoreInvalidationFails_RollsBackSkillChange()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (userId, skillId, categoryId) = await SeedEmployerAsync(fx);
        var otherSkill = new Skill { Name = $"SQL {Guid.NewGuid():N}", Category = "Backend" };
        fx.Db.Skills.Add(otherSkill);
        await fx.Db.SaveChangesAsync();
        var svc = CreateService(fx);
        var created = await svc.CreateAsync(userId, NewRequest(skillId, categoryId));
        Assert.True(created.Success, string.Join("; ", created.Errors));
        var jobId = created.Data!.Id;
        var (_, resume) = await MatchTestData.CreateCandidateAsync(fx, $"score-{Guid.NewGuid():N}@example.com");
        fx.Db.MatchScores.Add(new MatchScore
        {
            JobPostingId = jobId,
            ResumeId = resume.Id,
            MatchPercentage = 50,
            AlgorithmUsed = MatchScore.CoverageAlgorithm
        });
        await fx.Db.SaveChangesAsync();
        fx.Db.ChangeTracker.Clear();

        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(fx.Connection)
            .AddInterceptors(new FailMatchScoreDeleteInterceptor())
            .Options;
        await using var db = new ApplicationDbContext(options);
        var failingSvc = new JobService(
            db,
            new JobPostingRepository(db),
            new EntitlementService(db, TimeProvider.System),
            new StubJobAlertService(),
            NullLogger<JobService>.Instance,
            TimeProvider.System);

        await Assert.ThrowsAsync<InvalidOperationException>(() => failingSvc.AssignSkillsAsync(
            userId,
            jobId,
            new AssignSkillsRequest { Skills = [new JobSkillInput { SkillId = otherSkill.Id, ImportanceWeight = 7 }] }));

        fx.Db.ChangeTracker.Clear();
        var storedSkillIds = await fx.Db.JobSkills.AsNoTracking()
            .Where(skill => skill.JobPostingId == jobId)
            .Select(skill => skill.SkillId)
            .ToListAsync();
        Assert.Equal([skillId], storedSkillIds);
        Assert.Equal(1, await fx.Db.MatchScores.AsNoTracking().CountAsync(score => score.JobPostingId == jobId));
    }

    [Fact]
    public async Task Update_WhenScoreInvalidationFails_RollsBackAndRetryApplies()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (userId, skillId, categoryId) = await SeedEmployerAsync(fx);
        var otherSkill = new Skill { Name = $"SQL {Guid.NewGuid():N}", Category = "Backend" };
        fx.Db.Skills.Add(otherSkill);
        await fx.Db.SaveChangesAsync();
        var svc = CreateService(fx);
        var created = await svc.CreateAsync(userId, NewRequest(skillId, categoryId));
        Assert.True(created.Success, string.Join("; ", created.Errors));
        var jobId = created.Data!.Id;
        var (_, resume) = await MatchTestData.CreateCandidateAsync(fx, $"score-upd-{Guid.NewGuid():N}@example.com");
        fx.Db.MatchScores.Add(new MatchScore
        {
            JobPostingId = jobId,
            ResumeId = resume.Id,
            MatchPercentage = 50,
            AlgorithmUsed = MatchScore.CoverageAlgorithm
        });
        await fx.Db.SaveChangesAsync();
        fx.Db.ChangeTracker.Clear();

        var interceptor = new FailMatchScoreDeleteInterceptor();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(fx.Connection)
            .AddInterceptors(interceptor)
            .Options;
        await using var db = new ApplicationDbContext(options);
        var failingSvc = new JobService(
            db,
            new JobPostingRepository(db),
            new EntitlementService(db, TimeProvider.System),
            new StubJobAlertService(),
            NullLogger<JobService>.Instance,
            TimeProvider.System);
        var update = new UpdateJobRequest
        {
            Title = "Senior .NET Developer",
            Description = "Build things.",
            SalaryMin = 1000,
            SalaryMax = 2000,
            ExperienceRequired = 3,
            JobType = JobType.FullTime,
            Status = JobStatus.Draft,
            Skills = [new JobSkillInput { SkillId = otherSkill.Id, ImportanceWeight = 7 }],
            CategoryIds = [categoryId]
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() => failingSvc.UpdateAsync(userId, jobId, update));

        // Same context: an unrelated save must not flush the rolled-back update.
        db.Notifications.Add(new Notification
        {
            UserId = userId,
            Title = "Unrelated",
            Content = "Unrelated save.",
            Kind = "test",
            CreatedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync();

        fx.Db.ChangeTracker.Clear();
        Assert.Equal([skillId], await fx.Db.JobSkills.AsNoTracking()
            .Where(skill => skill.JobPostingId == jobId).Select(skill => skill.SkillId).ToListAsync());
        Assert.Equal(1, await fx.Db.MatchScores.AsNoTracking().CountAsync(score => score.JobPostingId == jobId));

        interceptor.FailDeletes = false;
        var retry = await failingSvc.UpdateAsync(userId, jobId, update);
        Assert.True(retry.Success, string.Join("; ", retry.Errors));
        Assert.Equal([otherSkill.Id], await fx.Db.JobSkills.AsNoTracking()
            .Where(skill => skill.JobPostingId == jobId).Select(skill => skill.SkillId).ToListAsync());
        Assert.Equal(0, await fx.Db.MatchScores.AsNoTracking().CountAsync(score => score.JobPostingId == jobId));
    }

    private sealed class FailFirstJobDeleteInterceptor : DbCommandInterceptor
    {
        private bool _failed;

        private bool ShouldFail(DbCommand command) =>
            !_failed
            && command.CommandText.Contains("DELETE", StringComparison.OrdinalIgnoreCase)
            && command.CommandText.Contains("JobPostings", StringComparison.OrdinalIgnoreCase);

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (ShouldFail(command))
            {
                _failed = true;
                throw new InvalidOperationException("Injected job delete failure.");
            }

            return ValueTask.FromResult(result);
        }

        // EF SQLite may run deletes with RETURNING through the reader path.
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (ShouldFail(command))
            {
                _failed = true;
                throw new InvalidOperationException("Injected job delete failure.");
            }

            return ValueTask.FromResult(result);
        }
    }

    private sealed class GateAfterJobCloseInterceptor : DbCommandInterceptor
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
            if (command.CommandText.Contains("UPDATE", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains("JobPostings", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains("Status", StringComparison.OrdinalIgnoreCase)
                && Interlocked.Exchange(ref done, 1) == 0)
            {
                Locked.TrySetResult();
                await Release.Task;
            }
            return result;
        }
    }

    private sealed class SignalOnAssignTransactionStartingInterceptor : DbTransactionInterceptor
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

    private sealed class JobLockTouchExecutedRecorder : DbCommandInterceptor
    {
        public bool Executed { get; private set; }

        public override ValueTask<int> NonQueryExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            int result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("JobPostings", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains("ExpiryDate", StringComparison.OrdinalIgnoreCase))
            {
                Executed = true;
            }
            return ValueTask.FromResult(result);
        }
    }

    private sealed class FlipJobToClosedOnLockInterceptor(int jobId) : DbCommandInterceptor
    {
        public bool Flipped { get; private set; }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (!Flipped
                && command.CommandText.Contains("JobPostings", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains("ExpiryDate", StringComparison.OrdinalIgnoreCase))
            {
                Flipped = true;
                await using var flip = command.Connection!.CreateCommand();
                flip.CommandText = "UPDATE JobPostings SET Status = 2 WHERE Id = @p0";
                flip.Connection = command.Connection;
                flip.Transaction = command.Transaction;
                var parameter = flip.CreateParameter();
                parameter.ParameterName = "@p0";
                parameter.Value = jobId;
                flip.Parameters.Add(parameter);
                await flip.ExecuteNonQueryAsync(cancellationToken);
            }

            return result;
        }
    }

    private sealed class FailMatchScoreDeleteInterceptor : DbCommandInterceptor
    {
        public bool FailDeletes { get; set; } = true;

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (FailDeletes
                && command.CommandText.Contains("DELETE", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains("MatchScores", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Injected match-score delete failure.");
            }

            return ValueTask.FromResult(result);
        }
    }
}
