using System.Globalization;
using hotjob.Data;
using hotjob.DTOs.JobAlerts;
using hotjob.DTOs.ML;
using hotjob.Models;
using hotjob.Models.Job;
using hotjob.Services.Common;
using hotjob.Services.ML;
using hotjob.Services.Notifications;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace hotjob.Services.JobAlerts;

/// <summary>
/// Job alerts (contract D11): on publish, score every active candidate's resumes
/// and create one in-app notification per candidate whose best resume clears the threshold.
/// Free for all candidates.
/// </summary>
public sealed class JobAlertService(
    ApplicationDbContext dbContext,
    IMatchScoreService matchScoreService,
    IOptions<JobAlertsOptions> options,
    TimeProvider timeProvider,
    ILogger<JobAlertService> logger,
    INotificationBroadcaster? broadcaster = null) : IJobAlertService
{
    private const string TitlePrefix = "New matching job: ";

    // A job whose fan-out keeps failing would otherwise sit at the front of the
    // sweep's Id-ordered batch forever and starve later jobs.
    private const int MaxFanOutAttempts = 5;

    public async Task<int> NotifyForPublishedJobAsync(
        int jobPostingId,
        CancellationToken cancellationToken = default)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var job = await dbContext.JobPostings
            .AsNoTracking()
            .Where(row => row.Id == jobPostingId)
            .WhereCompanyApproved()
            .Where(row => row.Company.IsActive)
            .Select(row => new
            {
                row.Id,
                row.Title,
                row.Status,
                row.ExpiryDate,
                CompanyName = row.Company.CompanyName
            })
            .FirstOrDefaultAsync(cancellationToken);

        if (job is null)
        {
            logger.LogWarning("Job alerts skipped: job {JobId} no longer exists.", jobPostingId);
            return 0;
        }

        if (job.Status != JobStatus.Published || (job.ExpiryDate is { } expiry && expiry <= now))
        {
            return 0;
        }

        var candidateUserIds = await dbContext.Candidates
            .AsNoTracking()
            .Where(candidate => candidate.User.IsActive && candidate.JobAlertsEnabled)
            .Select(candidate => candidate.UserId)
            .OrderBy(userId => userId)
            .ToListAsync(cancellationToken);

        if (candidateUserIds.Count == 0)
        {
            await MarkFanOutCompletedAsync(job.Id, now, cancellationToken);
            return 0;
        }

        var resumeIdsByUser = (await dbContext.Resumes
                .AsNoTracking()
                .Where(resume => candidateUserIds.Contains(resume.Candidate.UserId))
                .Select(resume => new { resume.Id, resume.Candidate.UserId })
                .ToListAsync(cancellationToken))
            .GroupBy(row => row.UserId, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => group.Select(row => row.Id).ToList(),
                StringComparer.Ordinal);

        var alreadyNotified = (await dbContext.Notifications
                .AsNoTracking()
                .Where(notification => notification.Kind == NotificationKinds.JobAlert
                    && notification.RelatedJobPostingId == jobPostingId)
                .Select(notification => notification.UserId)
                .ToListAsync(cancellationToken))
            .ToHashSet(StringComparer.Ordinal);

        var minimumScore = options.Value.MinMatchPercent;
        var created = 0;
        var scored = 0;
        var unavailable = 0;
        var failures = 0;
        var cancelled = false;

        foreach (var userId in candidateUserIds)
        {
            if (alreadyNotified.Contains(userId)
                || !resumeIdsByUser.TryGetValue(userId, out var resumeIds)
                || resumeIds.Count == 0)
            {
                continue;
            }

            scored++;
            try
            {
                var (best, scoreFailed) = await BestScoreAsync(userId, job.Id, resumeIds, cancellationToken);
                if (scoreFailed)
                {
                    // A scorer error is retryable: leave the fan-out marker unset so the
                    // sweep re-scores instead of completing with a missing/understated alert.
                    failures++;
                }
                if (best is null)
                {
                    unavailable++;
                    continue;
                }

                if (best.MatchPercentage < minimumScore)
                {
                    continue;
                }

                var notification = new Notification
                {
                    UserId = userId,
                    Kind = NotificationKinds.JobAlert,
                    RelatedJobPostingId = job.Id,
                    Title = BuildTitle(job.Title),
                    Content = BuildContent(job.CompanyName, best.MatchPercentage),
                    IsRead = false,
                    CreatedAt = now
                };
                dbContext.Notifications.Add(notification);

                try
                {
                    await dbContext.SaveChangesAsync(cancellationToken);
                }
                catch (DbUpdateException exception)
                {
                    // ponytail: a concurrent publish can win the unique (UserId, Kind,
                    // RelatedJobPostingId) race; keep the other candidates' alerts and move on.
                    dbContext.Entry(notification).State = EntityState.Detached;
                    failures++;
                    logger.LogWarning(
                        exception,
                        "Job alert for user {UserId} and job {JobId} already exists; skipped the duplicate.",
                        userId, job.Id);
                    continue;
                }

                created++;
                logger.LogInformation(
                    "Created job alert {NotificationId} for user {UserId} on job {JobId} with a {Score}% match.",
                    notification.Id, userId, job.Id, best.MatchPercentage);

                // Job alerts live on their own page; the nav badge counts other notifications,
                // but the push still wakes the alerts page so it reloads without a refresh.
                if (broadcaster is not null)
                {
                    try
                    {
                        await broadcaster.NotifyAsync(userId, notification.Title, cancellationToken);
                    }
                    catch (Exception exception)
                    {
                        logger.LogWarning(
                            exception,
                            "Job alert push for user {UserId} on job {JobId} failed; the alert is saved.",
                            userId, job.Id);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Committed alerts and alreadyNotified make a later re-invocation resumable:
                // candidates not yet reached are picked up then, never silently skipped forever.
                logger.LogWarning(
                    "Job alert generation for job {JobId} cancelled at user {UserId}; a re-invocation resumes the remaining candidates.",
                    job.Id, userId);
                cancelled = true;
                break;
            }
            catch (Exception exception)
            {
                // Scoring may have staged MatchScore rows on this shared context before
                // failing; detaching only the Notification would poison every later
                // SaveChanges. Lists above are materialized and committed alerts are
                // already saved, so clearing the tracker is safe here.
                dbContext.ChangeTracker.Clear();
                failures++;
                logger.LogWarning(
                    exception,
                    "Job alert generation failed for user {UserId} on job {JobId}; continuing with the remaining candidates.",
                    userId, job.Id);
            }
        }

        if (scored > 0 && unavailable == scored)
        {
            logger.LogWarning(
                "Job alerts unavailable for every candidate on job {JobId}: {Count} candidate(s) had no available score.",
                job.Id, unavailable);
        }

        // Only a fully successful fan-out earns the marker: any caught per-candidate
        // failure (duplicate race included) leaves it null so the sweep retries,
        // where alreadyNotified dedupe makes the retry create only the missing alerts.
        if (!cancelled && failures == 0)
        {
            await MarkFanOutCompletedAsync(job.Id, now, cancellationToken);
        }
        else if (!cancelled)
        {
            var attempts = await dbContext.JobPostings
                .Where(row => row.Id == job.Id)
                .Select(row => row.AlertsFanOutAttempts)
                .SingleAsync(cancellationToken) + 1;
            await dbContext.JobPostings
                .Where(row => row.Id == job.Id)
                .ExecuteUpdateAsync(
                    setters => setters.SetProperty(row => row.AlertsFanOutAttempts, attempts),
                    cancellationToken);
            if (attempts >= MaxFanOutAttempts)
            {
                logger.LogError(
                    "Job-alert fan-out for job {JobId} failed {Attempts} times; marking it complete so the sweep can continue.",
                    job.Id, attempts);
                await MarkFanOutCompletedAsync(job.Id, now, cancellationToken);
            }
        }

        return created;
    }

    public async Task<ServiceResult<JobAlertsPageDto>> GetAlertsAsync(
        string? userId,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            return ServiceResult<JobAlertsPageDto>.Fail(
                ServiceErrorType.Unauthorized, "Not signed in.");
        }

        var candidateExists = await dbContext.Candidates
            .AsNoTracking()
            .AnyAsync(candidate => candidate.UserId == userId, cancellationToken);
        if (!candidateExists)
        {
            return ServiceResult<JobAlertsPageDto>.Fail(
                ServiceErrorType.NotFound, "Candidate profile not found.");
        }

        if (!await IsActiveUserAsync(userId, cancellationToken))
        {
            return ServiceResult<JobAlertsPageDto>.Fail(
                ServiceErrorType.Unauthorized, "Account is not active.");
        }

        page = Math.Max(page, 1);
        pageSize = Math.Clamp(pageSize, 1, 100);

        var now = timeProvider.GetUtcNow().UtcDateTime;
        IQueryable<int> visibleJobIds = dbContext.JobPostings
            .AsNoTracking()
            .Where(JobVisibility.OpenToCandidates(now))
            .Select(job => job.Id);

        var query = dbContext.Notifications
            .AsNoTracking()
            .Where(notification => notification.UserId == userId
                && notification.Kind == NotificationKinds.JobAlert
                && (notification.RelatedJobPostingId == null
                    || (notification.RelatedJobPostingId.HasValue
                        && visibleJobIds.Contains(notification.RelatedJobPostingId.Value))));

        var total = await query.CountAsync(cancellationToken);
        var unread = await query.CountAsync(notification => !notification.IsRead, cancellationToken);

        var offset = (long)(page - 1) * pageSize;
        IReadOnlyList<JobAlertDto> alerts = offset >= total
            ? Array.Empty<JobAlertDto>()
            : await query
                .OrderByDescending(notification => notification.CreatedAt)
                .ThenByDescending(notification => notification.Id)
                .Skip((int)offset)
                .Take(pageSize)
                .Select(notification => new JobAlertDto(
                    notification.Id,
                    notification.RelatedJobPostingId,
                    notification.Title,
                    notification.Content,
                    notification.IsRead,
                    notification.CreatedAt))
                .ToListAsync(cancellationToken);

        return ServiceResult<JobAlertsPageDto>.Ok(
            new JobAlertsPageDto(alerts, unread, total, page, pageSize));
    }

    public async Task<ServiceResult<bool>> GetJobAlertsEnabledAsync(
        string? userId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userId))
            return ServiceResult<bool>.Fail(ServiceErrorType.Unauthorized, "Not signed in.");

        var enabled = await dbContext.Candidates
            .AsNoTracking()
            .Where(candidate => candidate.UserId == userId)
            .Select(candidate => (bool?)candidate.JobAlertsEnabled)
            .FirstOrDefaultAsync(cancellationToken);
        if (enabled is null)
        {
            return ServiceResult<bool>.Fail(ServiceErrorType.NotFound, "Candidate profile not found.");
        }

        if (!await IsActiveUserAsync(userId, cancellationToken))
        {
            return ServiceResult<bool>.Fail(ServiceErrorType.Unauthorized, "Account is not active.");
        }

        return ServiceResult<bool>.Ok(enabled.Value);
    }

    public async Task<ServiceResult<bool>> SetJobAlertsEnabledAsync(
        string? userId,
        bool enabled,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userId))
            return ServiceResult<bool>.Fail(ServiceErrorType.Unauthorized, "Not signed in.");

        var candidate = await dbContext.Candidates
            .FirstOrDefaultAsync(candidate => candidate.UserId == userId, cancellationToken);
        if (candidate is null)
            return ServiceResult<bool>.Fail(ServiceErrorType.NotFound, "Candidate profile not found.");

        if (!await IsActiveUserAsync(userId, cancellationToken))
            return ServiceResult<bool>.Fail(ServiceErrorType.Unauthorized, "Account is not active.");

        candidate.JobAlertsEnabled = enabled;
        await dbContext.SaveChangesAsync(cancellationToken);
        return ServiceResult<bool>.Ok(enabled);
    }

    public async Task<ServiceResult<int>> MarkAllReadAsync(
        string? userId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            return ServiceResult<int>.Fail(ServiceErrorType.Unauthorized, "Not signed in.");
        }

        if (!await IsActiveUserAsync(userId, cancellationToken))
        {
            return ServiceResult<int>.Fail(ServiceErrorType.Unauthorized, "Account is not active.");
        }

        var now = timeProvider.GetUtcNow().UtcDateTime;
        IQueryable<int> visibleJobIds = dbContext.JobPostings
            .AsNoTracking()
            .Where(JobVisibility.OpenToCandidates(now))
            .Select(job => job.Id);

        var updated = await dbContext.Notifications
            .Where(notification => notification.UserId == userId
                && notification.Kind == NotificationKinds.JobAlert
                && !notification.IsRead
                && (notification.RelatedJobPostingId == null
                    || (notification.RelatedJobPostingId.HasValue
                        && visibleJobIds.Contains(notification.RelatedJobPostingId.Value))))
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(notification => notification.IsRead, true),
                cancellationToken);

        return ServiceResult<int>.Ok(updated);
    }

    private async Task<(MatchScoreDto? Best, bool Failed)> BestScoreAsync(
        string userId,
        int jobId,
        IReadOnlyList<int> resumeIds,
        CancellationToken cancellationToken)
    {
        MatchScoreDto? best = null;
        var failed = false;
        foreach (var resumeId in resumeIds)
        {
            var result = await matchScoreService.GetAsync(
                userId, jobId, resumeId, cancellationToken);
            if (!result.Success)
            {
                // Only a transient scorer failure is worth a sweep retry; a permanent
                // validation/not-found failure must not keep the fan-out marker unset forever.
                failed |= result.ErrorType is ServiceErrorType.Conflict or ServiceErrorType.ServiceUnavailable;
                logger.LogWarning(
                    "Match score lookup failed for user {UserId} on job {JobId} resume {ResumeId}: {Errors}",
                    userId, jobId, resumeId, string.Join("; ", result.Errors));
                continue;
            }
            if (result.Data is not { Available: true } score)
            {
                logger.LogWarning(
                    "Match score unavailable for user {UserId} on job {JobId} resume {ResumeId}: {Message}",
                    userId, jobId, resumeId, result.Data?.Message);
                continue;
            }

            if (best is null || score.MatchPercentage > best.MatchPercentage)
            {
                best = score;
            }
        }

        return (best, failed);
    }

    private Task MarkFanOutCompletedAsync(int jobId, DateTime now, CancellationToken cancellationToken) =>
        dbContext.JobPostings
            .Where(job => job.Id == jobId && job.AlertsFanOutCompletedAt == null)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(job => job.AlertsFanOutCompletedAt, now),
                cancellationToken);

    private Task<bool> IsActiveUserAsync(string userId, CancellationToken cancellationToken) =>
        dbContext.Users
            .AsNoTracking()
            .AnyAsync(user => user.Id == userId && user.IsActive, cancellationToken);

    private static string BuildTitle(string jobTitle) =>
        NotificationText.Title(TitlePrefix + jobTitle);

    private static string BuildContent(string companyName, double score) =>
        $"{companyName} · {Math.Floor(score).ToString("0", CultureInfo.InvariantCulture)}% skill coverage with your best CV";
}
