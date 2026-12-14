using hotjob.DTOs.Job;
using hotjob.Models.Job;
using hotjob.Repositories.Job;
using hotjob.Services.Billing;
using hotjob.Services.Job;
using hotjob.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace hotjob.Tests.JobTests;

/// <summary>
/// An admin approves a job's text and pay. Changing either on an approved or live job sends it back
/// for review, so a vetted posting cannot be swapped for different content after approval.
/// </summary>
public sealed class JobReReviewTests
{
    private static JobService CreateService(TestFixture fx) =>
        new(
            fx.Db,
            new JobPostingRepository(fx.Db),
            new EntitlementService(fx.Db, TimeProvider.System),
            new StubJobAlertService(),
            NullLogger<JobService>.Instance,
            TimeProvider.System);

    private static async Task<(string UserId, CreateJobRequest Create)> SeedAsync(TestFixture fx)
    {
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var employer = await MatchTestData.CreateEmployerAsync(fx, company.Id, "rereview-owner@example.com");
        var skill = await MatchTestData.GetOrCreateSkillAsync(fx, "C#");
        var category = new JobCategory { Name = "Backend re-review" };
        fx.Db.JobCategories.Add(category);
        await fx.Db.SaveChangesAsync();
        var create = new CreateJobRequest
        {
            Title = "Junior .NET",
            Description = "Maintain internal tools.",
            SalaryMin = 1000,
            SalaryMax = 2000,
            ExperienceRequired = 1,
            JobType = JobType.FullTime,
            Status = JobStatus.Published,
            Skills = new List<JobSkillInput> { new() { SkillId = skill.Id, ImportanceWeight = 5 } },
            CategoryIds = new List<int> { category.Id }
        };
        return (employer.UserId, create);
    }

    private static UpdateJobRequest Edit(CreateJobRequest from, JobStatus status) => new()
    {
        Title = from.Title,
        Description = from.Description,
        SalaryMin = from.SalaryMin,
        SalaryMax = from.SalaryMax,
        ExperienceRequired = from.ExperienceRequired,
        JobType = from.JobType,
        Status = status,
        Skills = from.Skills,
        CategoryIds = from.CategoryIds
    };

    private static async Task<int> CreateApprovedAsync(TestFixture fx, JobService service, string userId, CreateJobRequest create)
    {
        var created = await service.CreateAsync(userId, create);
        Assert.True(created.Success, string.Join("; ", created.Errors));
        Assert.Equal(JobStatus.PendingApproval, created.Data!.Status);
        await fx.ApproveJobAsync(created.Data.Id);
        return created.Data.Id;
    }

    private static async Task<int> CreatePublishedAsync(TestFixture fx, JobService service, string userId, CreateJobRequest create)
    {
        var id = await CreateApprovedAsync(fx, service, userId, create);
        var published = await service.UpdateAsync(userId, id, Edit(create, JobStatus.Published));
        Assert.True(published.Success, string.Join("; ", published.Errors));
        Assert.Equal(JobStatus.Published, published.Data!.Status);
        return id;
    }

    [Theory]
    [InlineData("title")]
    [InlineData("description")]
    [InlineData("salaryMin")]
    [InlineData("salaryMax")]
    [InlineData("jobType")]
    public async Task EditingReviewedContent_OfAPublishedJob_SendsItBackForReview(string field)
    {
        await using var fx = await TestFixture.CreateAsync();
        var (userId, create) = await SeedAsync(fx);
        var service = CreateService(fx);
        var jobId = await CreatePublishedAsync(fx, service, userId, create);

        var edit = Edit(create, JobStatus.Published);
        switch (field)
        {
            case "title": edit.Title = "Earn 5000$/day"; break;
            case "description": edit.Description = "Pay a 2,000,000 VND deposit to register."; break;
            case "salaryMin": edit.SalaryMin = 1500; break;
            case "salaryMax": edit.SalaryMax = 9000; break;
            case "jobType": edit.JobType = JobType.PartTime; break;
        }

        var updated = await service.UpdateAsync(userId, jobId, edit);

        Assert.True(updated.Success, string.Join("; ", updated.Errors));
        Assert.Equal(JobStatus.PendingApproval, updated.Data!.Status);
        Assert.NotNull(updated.Data.SubmittedForApprovalAt);
        fx.Db.ChangeTracker.Clear();
        Assert.Equal(JobStatus.PendingApproval, (await fx.Db.JobPostings.AsNoTracking().SingleAsync(j => j.Id == jobId)).Status);
    }

    [Fact]
    public async Task EditingReviewedContent_OfAnApprovedJob_WhilePublishing_GoesToReviewInstead()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (userId, create) = await SeedAsync(fx);
        var service = CreateService(fx);
        var jobId = await CreateApprovedAsync(fx, service, userId, create);

        var edit = Edit(create, JobStatus.Published);
        edit.Title = "Different role";
        var updated = await service.UpdateAsync(userId, jobId, edit);

        Assert.True(updated.Success, string.Join("; ", updated.Errors));
        Assert.Equal(JobStatus.PendingApproval, updated.Data!.Status);
    }

    [Fact]
    public async Task ReApprovedJob_CanBePublishedAgain()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (userId, create) = await SeedAsync(fx);
        var service = CreateService(fx);
        var jobId = await CreatePublishedAsync(fx, service, userId, create);
        var edit = Edit(create, JobStatus.Published);
        edit.Title = "Junior .NET (remote)";
        Assert.Equal(JobStatus.PendingApproval, (await service.UpdateAsync(userId, jobId, edit)).Data!.Status);

        await fx.ApproveJobAsync(jobId);
        var republished = await service.UpdateAsync(userId, jobId, edit);

        Assert.True(republished.Success, string.Join("; ", republished.Errors));
        Assert.Equal(JobStatus.Published, republished.Data!.Status);
        Assert.Equal("Junior .NET (remote)", republished.Data.Title);
    }

    [Fact]
    public async Task UnchangedContent_OrOnlyNonReviewedFields_KeepsTheJobLive()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (userId, create) = await SeedAsync(fx);
        var service = CreateService(fx);
        var jobId = await CreatePublishedAsync(fx, service, userId, create);

        // Surrounding whitespace is trimmed on save, so it is not a content change.
        var padded = Edit(create, JobStatus.Published);
        padded.Title = $"  {create.Title} ";
        padded.Description = $"{create.Description}\n";
        Assert.Equal(JobStatus.Published, (await service.UpdateAsync(userId, jobId, padded)).Data!.Status);

        var experience = Edit(create, JobStatus.Published);
        experience.ExperienceRequired = create.ExperienceRequired + 2;
        Assert.Equal(JobStatus.Published, (await service.UpdateAsync(userId, jobId, experience)).Data!.Status);
    }
}
