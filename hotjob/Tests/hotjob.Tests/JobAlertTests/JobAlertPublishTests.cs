using hotjob.DTOs.Job;
using hotjob.Models.Job;
using hotjob.Repositories.Job;
using hotjob.Services.Billing;
using hotjob.Services.Job;
using hotjob.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace hotjob.Tests.JobAlertTests;

/// <summary>
/// The publish hook fires exactly when a job actually becomes Published - which, with the
/// two-step approval flow, only happens after an admin approved it - and never blocks the
/// publish when alert generation fails (contract D11).
/// </summary>
public sealed class JobAlertPublishTests
{
    private static JobService CreateService(
        TestFixture fx,
        StubJobAlertService alerts,
        ILogger<JobService>? logger = null) =>
        new(
            fx.Db,
            new JobPostingRepository(fx.Db),
            new EntitlementService(fx.Db, TimeProvider.System),
            alerts,
            logger ?? NullLogger<JobService>.Instance, TimeProvider.System);

    private static async Task<(string UserId, int SkillId, int CategoryId)> SeedEmployerAsync(
        TestFixture fx,
        string email = "alerts-owner@example.com")
    {
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var employer = await MatchTestData.CreateEmployerAsync(fx, company.Id, email);
        var skill = await MatchTestData.GetOrCreateSkillAsync(fx, "C#");
        var category = new JobCategory { Name = $"Backend {Guid.NewGuid():N}" };
        fx.Db.JobCategories.Add(category);
        await fx.Db.SaveChangesAsync();
        return (employer.UserId, skill.Id, category.Id);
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

    private static UpdateJobRequest UpdateRequest(
        CreateJobRequest created,
        JobStatus status,
        string title = "Senior .NET Developer") => new()
        {
            Title = title,
            Description = created.Description,
            SalaryMin = created.SalaryMin,
            SalaryMax = created.SalaryMax,
            ExperienceRequired = created.ExperienceRequired,
            JobType = created.JobType,
            Status = status,
            Skills = created.Skills,
            CategoryIds = created.CategoryIds
        };

    [Fact]
    public async Task DraftCreate_DoesNotNotify()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (userId, skillId, categoryId) = await SeedEmployerAsync(fx);
        var alerts = new StubJobAlertService();

        var result = await CreateService(fx, alerts).CreateAsync(
            userId, NewRequest(skillId, categoryId, JobStatus.Draft));

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal(JobStatus.Draft, result.Data!.Status);
        Assert.Empty(alerts.PublishedJobIds);
    }

    /// <summary>Creates a job, has an admin approve it, then publishes it (the full two-step flow).</summary>
    private static async Task<JobDetailResponse> CreateApprovedAndPublishedAsync(
        TestFixture fx, JobService service, string userId, CreateJobRequest create)
    {
        var created = await service.CreateAsync(userId, create);
        Assert.True(created.Success, string.Join("; ", created.Errors));
        await fx.ApproveJobAsync(created.Data!.Id);

        var published = await service.UpdateAsync(userId, created.Data.Id, UpdateRequest(create, JobStatus.Published));
        Assert.True(published.Success, string.Join("; ", published.Errors));
        Assert.Equal(JobStatus.Published, published.Data!.Status);
        return published.Data;
    }

    [Fact]
    public async Task PublishedCreate_GoesToReview_AndDoesNotNotifyUntilPublished()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (userId, skillId, categoryId) = await SeedEmployerAsync(fx);
        var alerts = new StubJobAlertService();
        var service = CreateService(fx, alerts);
        var create = NewRequest(skillId, categoryId, JobStatus.Published);

        var created = await service.CreateAsync(userId, create);
        Assert.True(created.Success, string.Join("; ", created.Errors));
        Assert.Equal(JobStatus.PendingApproval, created.Data!.Status);
        Assert.Empty(alerts.PublishedJobIds);

        await fx.ApproveJobAsync(created.Data.Id);
        Assert.Empty(alerts.PublishedJobIds);

        var published = await service.UpdateAsync(userId, created.Data.Id, UpdateRequest(create, JobStatus.Published));
        Assert.True(published.Success, string.Join("; ", published.Errors));
        Assert.Equal(JobStatus.Published, published.Data!.Status);
        Assert.Equal(new[] { created.Data.Id }, alerts.PublishedJobIds);
    }

    [Fact]
    public async Task EditingAPublishedJob_DoesNotNotifyAgain()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (userId, skillId, categoryId) = await SeedEmployerAsync(fx);
        var alerts = new StubJobAlertService();
        var service = CreateService(fx, alerts);
        var create = NewRequest(skillId, categoryId, JobStatus.Published);
        var job = await CreateApprovedAndPublishedAsync(fx, service, userId, create);

        // An edit outside the reviewed text and pay keeps the job live (content edits go back to
        // review instead; see JobReReviewTests).
        var edit = UpdateRequest(create, JobStatus.Published);
        edit.ExperienceRequired = create.ExperienceRequired + 1;
        var updated = await service.UpdateAsync(userId, job.Id, edit);

        Assert.True(updated.Success, string.Join("; ", updated.Errors));
        Assert.Equal(JobStatus.Published, updated.Data!.Status);
        Assert.Equal(new[] { job.Id }, alerts.PublishedJobIds);
    }

    [Fact]
    public async Task DraftToPublished_SubmitsForReview_AndNotifiesOnceApprovedAndPublished()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (userId, skillId, categoryId) = await SeedEmployerAsync(fx);
        var alerts = new StubJobAlertService();
        var service = CreateService(fx, alerts);
        var create = NewRequest(skillId, categoryId, JobStatus.Draft);
        var created = await service.CreateAsync(userId, create);
        Assert.True(created.Success, string.Join("; ", created.Errors));

        var submitted = await service.UpdateAsync(userId, created.Data!.Id, UpdateRequest(create, JobStatus.Published));
        Assert.True(submitted.Success, string.Join("; ", submitted.Errors));
        Assert.Equal(JobStatus.PendingApproval, submitted.Data!.Status);
        Assert.NotNull(submitted.Data.SubmittedForApprovalAt);
        Assert.Empty(alerts.PublishedJobIds);

        await fx.ApproveJobAsync(created.Data.Id);
        var published = await service.UpdateAsync(userId, created.Data.Id, UpdateRequest(create, JobStatus.Published));

        Assert.True(published.Success, string.Join("; ", published.Errors));
        Assert.Equal(JobStatus.Published, published.Data!.Status);
        Assert.Equal(new[] { created.Data.Id }, alerts.PublishedJobIds);
    }

    [Fact]
    public async Task ReopeningAClosedJob_GoesBackToReview_AndNotifiesAgainWhenRepublished()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (userId, skillId, categoryId) = await SeedEmployerAsync(fx);
        var alerts = new StubJobAlertService();
        var service = CreateService(fx, alerts);
        var create = NewRequest(skillId, categoryId, JobStatus.Published);
        var job = await CreateApprovedAndPublishedAsync(fx, service, userId, create);

        var closed = await service.DeleteOrCloseAsync(userId, job.Id);
        Assert.True(closed.Success, string.Join("; ", closed.Errors));

        var reopened = await service.UpdateAsync(userId, job.Id, UpdateRequest(create, JobStatus.Published));
        Assert.True(reopened.Success, string.Join("; ", reopened.Errors));
        Assert.Equal(JobStatus.PendingApproval, reopened.Data!.Status);
        Assert.Null(reopened.Data.ReviewedAt);
        Assert.Single(alerts.PublishedJobIds);

        await fx.ApproveJobAsync(job.Id);
        var republished = await service.UpdateAsync(userId, job.Id, UpdateRequest(create, JobStatus.Published));

        Assert.True(republished.Success, string.Join("; ", republished.Errors));
        Assert.Equal(JobStatus.Published, republished.Data!.Status);
        Assert.Equal(new[] { job.Id, job.Id }, alerts.PublishedJobIds);
    }

    [Fact]
    public async Task RejectedJob_CanBeResubmittedForReview()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (userId, skillId, categoryId) = await SeedEmployerAsync(fx);
        var alerts = new StubJobAlertService();
        var service = CreateService(fx, alerts);
        var create = NewRequest(skillId, categoryId, JobStatus.Published);
        var created = await service.CreateAsync(userId, create);
        await fx.RejectJobAsync(created.Data!.Id, "Salary missing");

        var resubmitted = await service.UpdateAsync(userId, created.Data.Id, UpdateRequest(create, JobStatus.Published));

        Assert.True(resubmitted.Success, string.Join("; ", resubmitted.Errors));
        Assert.Equal(JobStatus.PendingApproval, resubmitted.Data!.Status);
        Assert.Null(resubmitted.Data.RejectionReason);
        Assert.Empty(alerts.PublishedJobIds);
    }

    [Fact]
    public async Task AlertFailure_DoesNotFailPublish_AndIsLoggedWithTheJob()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (userId, skillId, categoryId) = await SeedEmployerAsync(fx);
        var failure = new InvalidOperationException("alert backend unavailable");
        var alerts = new StubJobAlertService { PublishFailure = failure };
        var logger = new CapturingLogger<JobService>();
        var service = CreateService(fx, alerts, logger);

        var job = await CreateApprovedAndPublishedAsync(
            fx, service, userId, NewRequest(skillId, categoryId, JobStatus.Published));

        Assert.Equal(
            JobStatus.Published,
            await fx.Db.JobPostings
                .Where(posting => posting.Id == job.Id)
                .Select(posting => posting.Status)
                .SingleAsync());

        var error = Assert.Single(logger.Entries, entry => entry.Level == LogLevel.Error);
        Assert.Same(failure, error.Exception);
        Assert.Contains("published job", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(job.Id.ToString(), error.Message);
    }

    [Fact]
    public async Task PublishedUpdate_DispatchesFanOutInBackground_WhenScopeFactoryPresent()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (userId, skillId, categoryId) = await SeedEmployerAsync(fx);
        var alerts = new BlockingJobAlertService();
        using var provider = new ServiceCollection()
            .AddSingleton<hotjob.Services.JobAlerts.IJobAlertService>(alerts)
            .BuildServiceProvider();
        var service = new JobService(
            fx.Db,
            new JobPostingRepository(fx.Db),
            new EntitlementService(fx.Db, TimeProvider.System),
            alerts,
            NullLogger<JobService>.Instance,
            TimeProvider.System,
            scopeFactory: provider.GetRequiredService<IServiceScopeFactory>());
        var create = NewRequest(skillId, categoryId, JobStatus.Published);
        var created = await service.CreateAsync(userId, create);
        Assert.True(created.Success, string.Join("; ", created.Errors));
        await fx.ApproveJobAsync(created.Data!.Id);

        var published = await service.UpdateAsync(
            userId, created.Data.Id, UpdateRequest(create, JobStatus.Published));

        Assert.True(published.Success, string.Join("; ", published.Errors));
        // The fan-out started in the background but the publish already returned.
        await alerts.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(alerts.Recorded.Task.IsCompleted);

        alerts.Release.TrySetResult();
        await alerts.Recorded.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(new[] { created.Data.Id }, alerts.PublishedJobIds);
    }

    private sealed class BlockingJobAlertService : hotjob.Services.JobAlerts.IJobAlertService
    {
        public TaskCompletionSource Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Recorded { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public List<int> PublishedJobIds { get; } = new();

        public async Task<int> NotifyForPublishedJobAsync(
            int jobPostingId, CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            PublishedJobIds.Add(jobPostingId);
            Recorded.TrySetResult();
            return 1;
        }

        public Task<hotjob.Services.Common.ServiceResult<hotjob.DTOs.JobAlerts.JobAlertsPageDto>> GetAlertsAsync(
            string? userId, int page, int pageSize, CancellationToken cancellationToken = default) =>
            Task.FromResult(hotjob.Services.Common.ServiceResult<hotjob.DTOs.JobAlerts.JobAlertsPageDto>.Ok(
                new hotjob.DTOs.JobAlerts.JobAlertsPageDto(Array.Empty<hotjob.DTOs.JobAlerts.JobAlertDto>(), 0, 0, page, pageSize)));

        public Task<hotjob.Services.Common.ServiceResult<bool>> GetJobAlertsEnabledAsync(
            string? userId, CancellationToken cancellationToken = default) =>
            Task.FromResult(hotjob.Services.Common.ServiceResult<bool>.Ok(true));

        public Task<hotjob.Services.Common.ServiceResult<bool>> SetJobAlertsEnabledAsync(
            string? userId, bool enabled, CancellationToken cancellationToken = default) =>
            Task.FromResult(hotjob.Services.Common.ServiceResult<bool>.Ok(enabled));

        public Task<hotjob.Services.Common.ServiceResult<int>> MarkAllReadAsync(
            string? userId, CancellationToken cancellationToken = default) =>
            Task.FromResult(hotjob.Services.Common.ServiceResult<int>.Ok(0));
    }



    [Fact]
    public async Task PublishedUpdate_FanOutFailure_RetriesThreeAttemptsAndLogsEach()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (userId, skillId, categoryId) = await SeedEmployerAsync(fx);
        var alerts = new FailingJobAlertService();
        var logger = new CapturingLogger<JobService>();
        using var provider = new ServiceCollection()
            .AddSingleton<hotjob.Services.JobAlerts.IJobAlertService>(alerts)
            .BuildServiceProvider();
        var service = new JobService(
            fx.Db,
            new JobPostingRepository(fx.Db),
            new EntitlementService(fx.Db, TimeProvider.System),
            alerts,
            logger,
            TimeProvider.System,
            scopeFactory: provider.GetRequiredService<IServiceScopeFactory>());
        var create = NewRequest(skillId, categoryId, JobStatus.Published);
        var created = await service.CreateAsync(userId, create);
        Assert.True(created.Success, string.Join("; ", created.Errors));
        await fx.ApproveJobAsync(created.Data!.Id);

        var published = await service.UpdateAsync(
            userId, created.Data.Id, UpdateRequest(create, JobStatus.Published));

        Assert.True(published.Success, string.Join("; ", published.Errors));
        Assert.Equal(JobStatus.Published, published.Data!.Status);
        await alerts.ThirdCall.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (logger.Entries.Count(entry => entry.Level == LogLevel.Error) < 3
            && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.Equal(3, alerts.Calls);
        var errors = logger.Entries.Where(entry => entry.Level == LogLevel.Error).ToList();
        Assert.Equal(3, errors.Count);
        Assert.All(errors, entry =>
        {
            Assert.Contains(created.Data.Id.ToString(), entry.Message, StringComparison.Ordinal);
            Assert.Contains("attempt", entry.Message, StringComparison.OrdinalIgnoreCase);
        });
    }

    private sealed class FailingJobAlertService : hotjob.Services.JobAlerts.IJobAlertService
    {
        private int calls;

        public int Calls => Volatile.Read(ref calls);

        public TaskCompletionSource ThirdCall { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<int> NotifyForPublishedJobAsync(
            int jobPostingId, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref calls) >= 3)
            {
                ThirdCall.TrySetResult();
            }

            throw new InvalidOperationException("alert backend unavailable");
        }

        public Task<hotjob.Services.Common.ServiceResult<hotjob.DTOs.JobAlerts.JobAlertsPageDto>> GetAlertsAsync(
            string? userId, int page, int pageSize, CancellationToken cancellationToken = default) =>
            Task.FromResult(hotjob.Services.Common.ServiceResult<hotjob.DTOs.JobAlerts.JobAlertsPageDto>.Ok(
                new hotjob.DTOs.JobAlerts.JobAlertsPageDto(Array.Empty<hotjob.DTOs.JobAlerts.JobAlertDto>(), 0, 0, page, pageSize)));

        public Task<hotjob.Services.Common.ServiceResult<bool>> GetJobAlertsEnabledAsync(
            string? userId, CancellationToken cancellationToken = default) =>
            Task.FromResult(hotjob.Services.Common.ServiceResult<bool>.Ok(true));

        public Task<hotjob.Services.Common.ServiceResult<bool>> SetJobAlertsEnabledAsync(
            string? userId, bool enabled, CancellationToken cancellationToken = default) =>
            Task.FromResult(hotjob.Services.Common.ServiceResult<bool>.Ok(enabled));

        public Task<hotjob.Services.Common.ServiceResult<int>> MarkAllReadAsync(
            string? userId, CancellationToken cancellationToken = default) =>
            Task.FromResult(hotjob.Services.Common.ServiceResult<int>.Ok(0));
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception), exception));
    }
}
