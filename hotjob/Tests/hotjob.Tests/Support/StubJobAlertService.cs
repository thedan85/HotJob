using hotjob.DTOs.JobAlerts;
using hotjob.Services.Common;
using hotjob.Services.JobAlerts;

namespace hotjob.Tests.Support;

/// <summary>
/// Records publish notifications and can fail on demand, so job-publishing tests do not
/// need the real ML stack. The alert service itself is tested separately.
/// </summary>
public sealed class StubJobAlertService : IJobAlertService
{
    public List<int> PublishedJobIds { get; } = new();

    public Exception? PublishFailure { get; set; }

    public Exception? GetAlertsFailure { get; set; }

    public Func<string?, JobAlertsPageDto>? FeedForUser { get; set; }

    public int GetAlertsCalls { get; private set; }

    public int SetEnabledCalls { get; private set; }

    public int MarkAllReadCalls { get; private set; }

    public TaskCompletionSource? GetAlertsStarted { get; set; }

    public TaskCompletionSource? GetAlertsRelease { get; set; }

    public int GateOnGetAlertsCall { get; set; } = 1;

    public Task<int> NotifyForPublishedJobAsync(
        int jobPostingId,
        CancellationToken cancellationToken = default)
    {
        PublishedJobIds.Add(jobPostingId);
        return PublishFailure is null
            ? Task.FromResult(1)
            : Task.FromException<int>(PublishFailure);
    }

    public async Task<ServiceResult<JobAlertsPageDto>> GetAlertsAsync(
        string? userId,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        GetAlertsCalls++;
        if (GetAlertsFailure is not null)
        {
            throw GetAlertsFailure;
        }

        if (GetAlertsRelease is not null && GetAlertsCalls == GateOnGetAlertsCall)
        {
            GetAlertsStarted?.TrySetResult();
            await GetAlertsRelease.Task.WaitAsync(cancellationToken);
        }

        var feed = FeedForUser?.Invoke(userId)
            ?? new JobAlertsPageDto(Array.Empty<JobAlertDto>(), 0, 0, page, pageSize);
        return ServiceResult<JobAlertsPageDto>.Ok(feed);
    }

    public Task<ServiceResult<bool>> GetJobAlertsEnabledAsync(
        string? userId,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(ServiceResult<bool>.Ok(true));

    public Task<ServiceResult<bool>> SetJobAlertsEnabledAsync(
        string? userId,
        bool enabled,
        CancellationToken cancellationToken = default)
    {
        SetEnabledCalls++;
        return Task.FromResult(ServiceResult<bool>.Ok(enabled));
    }

    public Task<ServiceResult<int>> MarkAllReadAsync(
        string? userId,
        CancellationToken cancellationToken = default)
    {
        MarkAllReadCalls++;
        return Task.FromResult(ServiceResult<int>.Ok(0));
    }
}
