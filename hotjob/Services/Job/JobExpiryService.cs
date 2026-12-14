using hotjob.Data;
using hotjob.Models;
using hotjob.Models.Application;
using hotjob.Models.Job;
using hotjob.Services.Admin;
using Microsoft.EntityFrameworkCore;

namespace hotjob.Services.Job;

/// <summary>
/// Flips published postings past their deadline to <see cref="JobStatus.Expired"/>.
/// Runs once at startup, then on a timer. A separate scope keeps its DbContext
/// off the Blazor circuits.
/// </summary>
public sealed class JobExpiryService(
    IServiceScopeFactory scopeFactory,
    TimeProvider timeProvider,
    ILogger<JobExpiryService> logger) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopeFactory.CreateScope();
                var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                var now = timeProvider.GetUtcNow().UtcDateTime;
                var expired = await ExpireAsync(dbContext, now, stoppingToken);
                if (expired > 0)
                {
                    logger.LogInformation("Expired {Count} job postings.", expired);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Job expiry sweep failed.");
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

    /// <summary>
    /// Marks published postings whose deadline has passed as expired and closes their open
    /// applications (cancelling scheduled interviews) in the same transaction, so an expired
    /// job never leaves live applications behind. Idempotent: a posting already moved out of
    /// Published (by an earlier sweep or a concurrent write) contributes nothing.
    /// </summary>
    public static async Task<int> ExpireAsync(
        ApplicationDbContext dbContext,
        DateTime now,
        CancellationToken cancellationToken = default)
    {
        var candidates = await dbContext.JobPostings
            .AsNoTracking()
            .Where(job => job.Status == JobStatus.Published
                && job.ExpiryDate != null
                && job.ExpiryDate <= now)
            .ToListAsync(cancellationToken);
        if (candidates.Count == 0)
            return 0;

        var expired = 0;
        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            foreach (var job in candidates)
            {
                var affected = await dbContext.JobPostings
                    .Where(row => row.Id == job.Id
                        && row.Status == JobStatus.Published
                        && row.ExpiryDate != null
                        && row.ExpiryDate <= now)
                    .ExecuteUpdateAsync(
                        setters => setters.SetProperty(row => row.Status, JobStatus.Expired),
                        cancellationToken);
                if (affected == 0)
                    continue;
                expired++;

                var closure = await JobClosure.RejectOpenApplicationsForJobAsync(
                    dbContext, job, null, ApplicationHistoryNotes.JobExpired, now, cancellationToken);
                if (closure.Rejected > 0)
                {
                    await CompanyMemberNotifier.StageForActiveMembersAsync(
                        dbContext,
                        job.CompanyProfileId,
                        NotificationKinds.JobExpired,
                        "Job expired",
                        $"\"{job.Title}\" expired and is no longer open, so its open applications were closed.",
                        job.Id,
                        now,
                        cancellationToken);
                }
            }

            await dbContext.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return expired;
        }
        catch
        {
            // Rollback comes from disposing the transaction; drop staged/tracked state
            // written by conditional updates so the scoped context can be reused.
            dbContext.ChangeTracker.Clear();
            throw;
        }
    }
}
