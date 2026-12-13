using hotjob.Data;
using hotjob.Models.Job;
using hotjob.Services.Common;
using Microsoft.EntityFrameworkCore;

namespace hotjob.Services.JobAlerts;

/// <summary>
/// Startup/periodic reconciliation for job-alert fan-out. The immediate background
/// dispatch at publish time is best-effort; a restart or deploy mid-fan-out leaves
/// <see cref="JobPosting.AlertsFanOutCompletedAt"/> null, and this sweep re-runs
/// fan-out for those published jobs (alerts are deduped per user+job, so a re-run
/// only creates the missing ones). Runs once at startup, then on a timer, in its
/// own scopes so it never shares a DbContext with a Blazor circuit.
/// </summary>
public sealed class JobAlertFanOutSweepService(
    IServiceScopeFactory scopeFactory,
    TimeProvider timeProvider,
    ILogger<JobAlertFanOutSweepService> logger) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);
    private const int BatchSize = 50;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var processed = await ReconcileOnceAsync(stoppingToken);
                if (processed > 0)
                {
                    logger.LogInformation("Reconciled job-alert fan-out for {Count} job(s).", processed);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Job-alert fan-out sweep failed.");
            }

            try
            {
                await Task.Delay(Interval, timeProvider, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>Re-runs fan-out for one bounded batch of published jobs with no completion marker.</summary>
    public async Task<int> ReconcileOnceAsync(CancellationToken cancellationToken = default)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var jobIds = await dbContext.JobPostings
            .AsNoTracking()
            .Where(job => job.Status == JobStatus.Published
                && job.AlertsFanOutCompletedAt == null
                && (job.ExpiryDate == null || job.ExpiryDate > now))
            .WhereCompanyApproved()
            .Where(job => job.Company.IsActive)
            .OrderBy(job => job.Id)
            .Take(BatchSize)
            .Select(job => job.Id)
            .ToListAsync(cancellationToken);

        if (jobIds.Count == 0)
        {
            return 0;
        }

        var alerts = scope.ServiceProvider.GetRequiredService<IJobAlertService>();
        var processed = 0;
        foreach (var jobId in jobIds)
        {
            try
            {
                await alerts.NotifyForPublishedJobAsync(jobId, cancellationToken);
                processed++;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                // The marker stays null, so the next sweep retries this job.
                logger.LogWarning(
                    exception,
                    "Job-alert fan-out reconciliation failed for job {JobId}; it will be retried by the next sweep.",
                    jobId);
            }
        }

        return processed;
    }
}
