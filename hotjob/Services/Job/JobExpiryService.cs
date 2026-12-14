using hotjob.Data;
using hotjob.Models;
using hotjob.Models.Billing;
using hotjob.Models.Application;
using hotjob.Models.Job;
using hotjob.Services.Admin;
using hotjob.Services.Notifications;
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
                var broadcaster = scope.ServiceProvider.GetService<INotificationBroadcaster>();
                var now = timeProvider.GetUtcNow().UtcDateTime;
                var expired = await ExpireAsync(dbContext, now, stoppingToken, broadcaster, logger);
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
    /// Closes active postings that no longer fit the free quota after a paid plan expired.
    /// Published jobs are delisted first (oldest first); Draft/PendingApproval/Approved
    /// jobs are closed only once no published excess remains. The effective quota is
    /// read from the Free plan so an admin edit to that plan is honoured.
    /// </summary>
    public static async Task<int> EnforcePlanQuotaAsync(
        ApplicationDbContext dbContext,
        DateTime now,
        CancellationToken cancellationToken = default)
    {
        var quota = await dbContext.Plans
            .AsNoTracking()
            .Where(plan => plan.Code == Plan.FreeCode)
            .Select(plan => (int?)plan.JobQuota)
            .FirstOrDefaultAsync(cancellationToken) ?? 1;
        if (quota <= 0)
        {
            return 0;
        }

        var expiredCompanyIds = await dbContext.CompanyProfiles
            .AsNoTracking()
            .Where(profile => profile.PlanId != null && profile.PlanExpiresAt <= now)
            .Select(profile => profile.Id)
            .ToListAsync(cancellationToken);

        var closed = 0;
        foreach (var companyId in expiredCompanyIds)
        {
            var activeIds = await dbContext.JobPostings
                .AsNoTracking()
                .Where(job => job.CompanyProfileId == companyId
                    && (job.Status == JobStatus.Draft
                        || job.Status == JobStatus.PendingApproval
                        || job.Status == JobStatus.Approved
                        || job.Status == JobStatus.Published))
                .OrderByDescending(job => job.Status == JobStatus.Published ? 1 : 0)
                .ThenBy(job => job.CreatedAt)
                .ThenBy(job => job.Id)
                .Select(job => job.Id)
                .ToListAsync(cancellationToken);

            var excess = activeIds.Count - quota;
            if (excess <= 0)
            {
                continue;
            }

            var ids = activeIds.Take(excess).ToList();
            closed += await dbContext.JobPostings
                .Where(job => ids.Contains(job.Id))
                .ExecuteUpdateAsync(
                    setters => setters.SetProperty(job => job.Status, JobStatus.Closed),
                    cancellationToken);
        }

        return closed;
    }

    /// <summary>
    /// Marks published postings whose deadline has passed as expired and closes their open
    /// applications (cancelling scheduled interviews), notifying candidates and the company's
    /// employers. Each posting commits in its own transaction: a failure on one job rolls
    /// back only that job (logged when a logger is supplied) and the sweep continues, so a
    /// poison posting cannot block every later sweep. Idempotent: a posting already moved
    /// out of Published (by an earlier sweep or a concurrent write) contributes nothing.
    /// Push notifications are sent after each job's commit, never inside its transaction.
    /// </summary>
    public static async Task<int> ExpireAsync(
        ApplicationDbContext dbContext,
        DateTime now,
        CancellationToken cancellationToken = default,
        INotificationBroadcaster? broadcaster = null,
        ILogger? logger = null)
    {
        var candidates = await dbContext.JobPostings
            .AsNoTracking()
            .Where(job => job.Status == JobStatus.Published
                && job.ExpiryDate != null
                && job.ExpiryDate <= now)
            .OrderBy(job => job.Id)
            .ToListAsync(cancellationToken);

        var expired = 0;
        foreach (var job in candidates)
        {
            var candidateIds = new List<string>();
            var employerIds = new List<string>();
            try
            {
                await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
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

                var closure = await JobClosure.RejectOpenApplicationsForJobAsync(
                    dbContext, job, null, ApplicationHistoryNotes.JobExpired, now, cancellationToken);
                candidateIds = closure.CandidateUserIds;
                employerIds = (await CompanyMemberNotifier.StageForActiveMembersWithRecipientsAsync(
                    dbContext,
                    job.CompanyProfileId,
                    NotificationKinds.JobExpired,
                    "Job expired",
                    closure.Rejected > 0
                        ? $"\"{job.Title}\" expired and is no longer open, so its open applications were closed."
                        : $"\"{job.Title}\" expired and is no longer open.",
                    job.Id,
                    now,
                    cancellationToken)).Recipients;
                await dbContext.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                expired++;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                dbContext.ChangeTracker.Clear();
                throw;
            }
            catch (Exception exception)
            {
                // This job's transaction rolls back on dispose; drop its staged/tracked state
                // and move on so one poison posting cannot block the whole sweep.
                logger?.LogError(exception, "Failed to expire job posting {JobId}; continuing the sweep.", job.Id);
                dbContext.ChangeTracker.Clear();
                continue;
            }

            if (broadcaster is not null)
            {
                try
                {
                    foreach (var userId in candidateIds)
                        await broadcaster.NotifyAsync(userId, "Application closed", cancellationToken);
                    foreach (var userId in employerIds)
                        await broadcaster.NotifyAsync(userId, "Job expired", cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    logger?.LogError(exception, "Failed to push expiry notifications for job posting {JobId}.", job.Id);
                }
            }
        }

        return expired;
    }
}
