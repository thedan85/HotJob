using hotjob.Data;
using hotjob.Models;
using hotjob.Models.Application;
using hotjob.Models.Job;
using Microsoft.EntityFrameworkCore;

namespace hotjob.Services.Job;

/// <summary>Shared side effects of taking a job off the market (employer close or admin removal).</summary>
internal static class JobClosure
{
    public static readonly ApplicationStatus[] OpenStatuses =
    [
        ApplicationStatus.Pending,
        ApplicationStatus.Viewed,
        ApplicationStatus.Shortlisted,
        ApplicationStatus.Interviewing
    ];

    /// <summary>
    /// Touch-locks a JobPostings row inside the caller's transaction (same pattern as
    /// ApplicationService.ApplyAsync): MySQL takes a real row lock with SELECT ... FOR UPDATE;
    /// other providers execute a same-value update so the write lock serializes writers.
    /// A concurrent ApplyAsync holds this lock from its recheck until it commits, so locking
    /// here before reading applications closes the gap where an application lands between a
    /// cascade's fresh query and its commit.
    /// </summary>
    public static async Task LockJobRowAsync(
        ApplicationDbContext dbContext,
        int jobId,
        CancellationToken cancellationToken)
    {
        if ((dbContext.Database.ProviderName?.Contains("MySql", StringComparison.OrdinalIgnoreCase)) == true)
        {
            await dbContext.Database.SqlQueryRaw<int>(
                "SELECT Id FROM JobPostings WHERE Id = @p0 FOR UPDATE", jobId)
                .ToListAsync(cancellationToken);
            return;
        }

        // Self-assign expiry: a write lock without reverting a concurrent expiry edit
        // to the value this caller captured before its transaction.
        await dbContext.JobPostings
            .Where(row => row.Id == jobId)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(row => row.ExpiryDate, row => row.ExpiryDate),
                cancellationToken);
    }

    /// <summary>
    /// Rejects every open application, records history with <paramref name="historyNote"/>, cancels
    /// the scheduled interviews of those applications and notifies each affected candidate.
    /// Requires <c>job.Applications</c> with <c>Candidate</c> loaded. Changes are only staged
    /// (interviews are loaded as tracked entities); the caller saves.
    /// </summary>
    public static async Task<int> RejectOpenApplicationsAsync(
        ApplicationDbContext dbContext,
        JobPosting job,
        string? actorUserId,
        string historyNote,
        DateTime now,
        CancellationToken cancellationToken) =>
        (await RejectOpenApplicationsCoreAsync(dbContext, job, job.Applications, actorUserId, historyNote, now, cancellationToken)).Rejected;

    /// <summary>
    /// Admin remove path: rejects each caller-supplied (freshly re-queried in-tx) application with a
    /// per-application conditional update (<c>Id + CurrentStatus still open</c>) executed in the
    /// caller's transaction, so an application withdrawn since the reload is skipped instead of being
    /// overwritten by a tracked PK update, while one that merely advanced to another open status is
    /// still closed. Only actually-rejected applications get history, a candidate notification and
    /// interview cancellation. Returns affected candidate user ids.
    /// </summary>
    public static async Task<(int Rejected, List<string> CandidateUserIds)> RejectOpenApplicationsForAdminAsync(
        ApplicationDbContext dbContext,
        JobPosting job,
        IReadOnlyList<Application> applications,
        string? actorUserId,
        string historyNote,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var rejected = 0;
        var candidateUserIds = new List<string>();
        var openUserIds = applications
            .Where(row => OpenStatuses.Contains(row.CurrentStatus))
            .Select(row => row.Candidate.UserId)
            .Distinct()
            .ToList();
        var activeUserIds = (await dbContext.Users
            .AsNoTracking()
            .Where(user => openUserIds.Contains(user.Id) && user.IsActive)
            .Select(user => user.Id)
            .ToListAsync(cancellationToken)).ToHashSet(StringComparer.Ordinal);
        var openStatuses = OpenStatuses.ToList();
        foreach (var application in applications.Where(row => OpenStatuses.Contains(row.CurrentStatus)))
        {
            var updated = await dbContext.Applications
                .Where(row => row.Id == application.Id && openStatuses.Contains(row.CurrentStatus))
                .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.CurrentStatus, ApplicationStatus.Rejected), cancellationToken);
            if (updated == 0)
                continue;

            var cancelledInterviews = await dbContext.Interviews
                .Where(interview => interview.ApplicationId == application.Id && interview.Status == InterviewStatus.Scheduled)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(interview => interview.Status, InterviewStatus.Cancelled)
                    .SetProperty(interview => interview.Revision, interview => interview.Revision + 1), cancellationToken);
            dbContext.ApplicationStatusHistories.Add(new ApplicationStatusHistory
            {
                ApplicationId = application.Id,
                Status = ApplicationStatus.Rejected,
                ChangedByUserId = actorUserId,
                Notes = historyNote,
                ChangedAt = now
            });
            if (activeUserIds.Contains(application.Candidate.UserId))
            {
                dbContext.Notifications.Add(new Notification
                {
                    UserId = application.Candidate.UserId,
                    Title = "Application closed",
                    Content = cancelledInterviews > 0
                        ? $"The job \"{job.Title}\" is no longer open, so your application was closed and your scheduled interview was cancelled."
                        : $"The job \"{job.Title}\" is no longer open, so your application was closed.",
                    RelatedJobPostingId = job.Id,
                    IsRead = false,
                    CreatedAt = now
                });
                candidateUserIds.Add(application.Candidate.UserId);
            }
            rejected++;
        }

        return (rejected, candidateUserIds.Distinct().ToList());
    }

    /// <summary>
    /// Fresh-query variant for callers that do not already hold the job's applications
    /// (job rejection, company rejection/deactivation, expiry): re-queries the job's open
    /// applications inside the caller's transaction, reloads each one, then delegates to
    /// the conditional-update admin path. Applications withdrawn or deleted since the
    /// re-query are skipped. Changes are only staged apart from the conditional updates,
    /// which run in the caller's transaction; the caller saves/commits.
    /// </summary>
    public static async Task<(int Rejected, List<string> CandidateUserIds)> RejectOpenApplicationsForJobAsync(
        ApplicationDbContext dbContext,
        JobPosting job,
        string? actorUserId,
        string historyNote,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var openStatuses = OpenStatuses.ToList();
        var freshApplications = await dbContext.Applications
            .Include(application => application.Candidate)
            .Where(application => application.JobPostingId == job.Id
                && openStatuses.Contains(application.CurrentStatus))
            .ToListAsync(cancellationToken);
        var toClose = new List<Application>();
        foreach (var application in freshApplications)
        {
            try
            {
                await dbContext.Entry(application).ReloadAsync(cancellationToken);
            }
            catch (DbUpdateConcurrencyException)
            {
                // Row deleted between the re-query and the reload: nothing left to close.
                dbContext.Entry(application).State = EntityState.Detached;
                continue;
            }
            if (OpenStatuses.Contains(application.CurrentStatus))
                toClose.Add(application);
        }

        return await RejectOpenApplicationsForAdminAsync(
            dbContext, job, toClose, actorUserId, historyNote, now, cancellationToken);
    }

    /// <summary>
    /// Company-wide variant for company rejection/deactivation. Locks **all** of the company's
    /// job rows in id order with a locking/current read first — a job with zero open applications
    /// at query time can otherwise receive a concurrent application while this transaction runs.
    /// Application rows are only projected (AsNoTracking ids) after every job lock is held, and
    /// callers run this cascade at READ COMMITTED, so rows committed while a lock was waited on
    /// are visible to the projection instead of hiding behind an earlier read view. Closing is
    /// bulk per job (touch-lock, reject, interview cancel), retrying a bounded number of rounds
    /// so rows that advanced between open statuses are still closed. Runs in the caller's
    /// transaction; the caller saves/commits. Returns distinct candidate user ids notified.
    /// </summary>
    public static async Task<List<string>> RejectOpenApplicationsForCompanyAsync(
        ApplicationDbContext dbContext,
        int companyId,
        string? actorUserId,
        string historyNote,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var jobIds = await LockCompanyJobRowsAsync(dbContext, companyId, cancellationToken);
        if (jobIds.Count == 0)
            return [];
        var titles = (await dbContext.JobPostings
            .AsNoTracking()
            .Where(job => jobIds.Contains(job.Id))
            .Select(job => new { job.Id, job.Title })
            .ToListAsync(cancellationToken))
            .ToDictionary(row => row.Id, row => row.Title);
        var candidateUserIds = new List<string>();
        foreach (var jobId in jobIds)
        {
            candidateUserIds.AddRange(await BulkCloseOpenApplicationsForJobAsync(
                dbContext, jobId, titles.GetValueOrDefault(jobId) ?? string.Empty, actorUserId, historyNote, now, cancellationToken));
        }
        return candidateUserIds.Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>Locking/current read of every company job row in id order. Returns the locked ids.</summary>
    private static async Task<List<int>> LockCompanyJobRowsAsync(
        ApplicationDbContext dbContext,
        int companyId,
        CancellationToken cancellationToken)
    {
        if ((dbContext.Database.ProviderName?.Contains("MySql", StringComparison.OrdinalIgnoreCase)) == true)
        {
            return await dbContext.Database.SqlQueryRaw<int>(
                "SELECT Id FROM JobPostings WHERE CompanyProfileId = @p0 ORDER BY Id FOR UPDATE", companyId)
                .ToListAsync(cancellationToken);
        }
        var jobIds = await dbContext.JobPostings
            .AsNoTracking()
            .Where(job => job.CompanyProfileId == companyId)
            .OrderBy(job => job.Id)
            .Select(job => job.Id)
            .ToListAsync(cancellationToken);
        foreach (var jobId in jobIds)
            await LockJobRowAsync(dbContext, jobId, cancellationToken);
        return jobIds;
    }

    /// <summary>
    /// Bulk-closes one job's open applications. Projects ids AsNoTracking, touch-locks those
    /// application rows in bulk (excluding any that left open status meanwhile), bulk-rejects
    /// the locked set, bulk-cancels their scheduled interviews, then stages history/notifications
    /// only for rows actually rejected here. Bounded retry rounds re-project still-open rows so
    /// an application that advanced to another open status mid-pass is closed in the next round.
    /// </summary>
    private static async Task<List<string>> BulkCloseOpenApplicationsForJobAsync(
        ApplicationDbContext dbContext,
        int jobId,
        string jobTitle,
        string? actorUserId,
        string historyNote,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var openStatuses = OpenStatuses.ToList();
        var notified = new List<string>();
        for (var round = 0; round < 3; round++)
        {
            var rows = await dbContext.Applications
                .AsNoTracking()
                .Where(application => application.JobPostingId == jobId
                    && openStatuses.Contains(application.CurrentStatus))
                .Select(application => new { application.Id, CandidateUserId = application.Candidate.UserId })
                .ToListAsync(cancellationToken);
            if (rows.Count == 0)
                break;
            var ids = rows.Select(row => row.Id).ToList();
            await dbContext.Applications
                .Where(application => ids.Contains(application.Id)
                    && openStatuses.Contains(application.CurrentStatus))
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(application => application.CurrentStatus, application => application.CurrentStatus),
                    cancellationToken);
            var lockedRows = await dbContext.Applications
                .AsNoTracking()
                .Where(application => ids.Contains(application.Id)
                    && openStatuses.Contains(application.CurrentStatus))
                .Select(application => new { application.Id, CandidateUserId = application.Candidate.UserId })
                .ToListAsync(cancellationToken);
            if (lockedRows.Count == 0)
                continue;
            var lockedIds = lockedRows.Select(row => row.Id).ToList();
            var updated = await dbContext.Applications
                .Where(application => lockedIds.Contains(application.Id)
                    && openStatuses.Contains(application.CurrentStatus))
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(application => application.CurrentStatus, ApplicationStatus.Rejected),
                    cancellationToken);
            var closedIds = updated == lockedIds.Count
                ? lockedIds
                : await dbContext.Applications
                    .AsNoTracking()
                    .Where(application => lockedIds.Contains(application.Id)
                        && application.CurrentStatus == ApplicationStatus.Rejected)
                    .Select(application => application.Id)
                    .ToListAsync(cancellationToken);
            if (closedIds.Count == 0)
                break;
            var closedSet = closedIds.ToHashSet();
            var closedRows = lockedRows.Where(row => closedSet.Contains(row.Id)).ToList();
            // Touch-lock the scheduled interviews in bulk first, so a concurrent completion,
            // cancellation or new scheduling cannot change the set between this query and the
            // cancel update below and skew the notification text.
            await dbContext.Interviews
                .Where(interview => closedIds.Contains(interview.ApplicationId)
                    && interview.Status == InterviewStatus.Scheduled)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(interview => interview.Status, interview => interview.Status),
                    cancellationToken);
            var withInterview = (await dbContext.Interviews
                .AsNoTracking()
                .Where(interview => closedIds.Contains(interview.ApplicationId)
                    && interview.Status == InterviewStatus.Scheduled)
                .Select(interview => interview.ApplicationId)
                .Distinct()
                .ToListAsync(cancellationToken)).ToHashSet();
            await dbContext.Interviews
                .Where(interview => closedIds.Contains(interview.ApplicationId)
                    && interview.Status == InterviewStatus.Scheduled)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(interview => interview.Status, InterviewStatus.Cancelled)
                    .SetProperty(interview => interview.Revision, interview => interview.Revision + 1),
                    cancellationToken);
            var closedUserIds = closedRows.Select(row => row.CandidateUserId).Distinct().ToList();
            var activeUserIds = (await dbContext.Users
                .AsNoTracking()
                .Where(user => closedUserIds.Contains(user.Id) && user.IsActive)
                .Select(user => user.Id)
                .ToListAsync(cancellationToken)).ToHashSet(StringComparer.Ordinal);
            dbContext.ApplicationStatusHistories.AddRange(closedRows.Select(row => new ApplicationStatusHistory
            {
                ApplicationId = row.Id,
                Status = ApplicationStatus.Rejected,
                ChangedByUserId = actorUserId,
                Notes = historyNote,
                ChangedAt = now
            }));
            foreach (var row in closedRows)
            {
                if (!activeUserIds.Contains(row.CandidateUserId))
                    continue;
                dbContext.Notifications.Add(new Notification
                {
                    UserId = row.CandidateUserId,
                    Title = "Application closed",
                    Content = withInterview.Contains(row.Id)
                        ? $"The job \"{jobTitle}\" is no longer open, so your application was closed and your scheduled interview was cancelled."
                        : $"The job \"{jobTitle}\" is no longer open, so your application was closed.",
                    RelatedJobPostingId = jobId,
                    IsRead = false,
                    CreatedAt = now
                });
                notified.Add(row.CandidateUserId);
            }
        }
        return notified.Distinct(StringComparer.Ordinal).ToList();
    }

    private static async Task<(int Rejected, List<string> CandidateUserIds)> RejectOpenApplicationsCoreAsync(
        ApplicationDbContext dbContext,
        JobPosting job,
        IEnumerable<Application> applications,
        string? actorUserId,
        string historyNote,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var open = applications
            .Where(application => OpenStatuses.Contains(application.CurrentStatus))
            .ToList();
        if (open.Count == 0)
            return (0, []);

        var openIds = open.Select(application => application.Id).ToList();
        var scheduled = await dbContext.Interviews
            .Where(interview => openIds.Contains(interview.ApplicationId) && interview.Status == InterviewStatus.Scheduled)
            .ToListAsync(cancellationToken);
        foreach (var interview in scheduled)
        {
            interview.Status = InterviewStatus.Cancelled;
            // Automatic cancellation advances the revision so an employer edit
            // begun at the pre-removal revision loses its guarded update.
            interview.Revision++;
        }

        var openUserIds = open.Select(application => application.Candidate.UserId).Distinct().ToList();
        var activeUserIds = (await dbContext.Users
            .AsNoTracking()
            .Where(user => openUserIds.Contains(user.Id) && user.IsActive)
            .Select(user => user.Id)
            .ToListAsync(cancellationToken)).ToHashSet(StringComparer.Ordinal);

        var withCancelledInterview = scheduled.Select(interview => interview.ApplicationId).ToHashSet();
        foreach (var application in open)
        {
            application.CurrentStatus = ApplicationStatus.Rejected;
            dbContext.ApplicationStatusHistories.Add(new ApplicationStatusHistory
            {
                ApplicationId = application.Id,
                Status = ApplicationStatus.Rejected,
                ChangedByUserId = actorUserId,
                Notes = historyNote,
                ChangedAt = now
            });
            if (activeUserIds.Contains(application.Candidate.UserId))
            {
                dbContext.Notifications.Add(new Notification
                {
                    UserId = application.Candidate.UserId,
                    Title = "Application closed",
                    Content = withCancelledInterview.Contains(application.Id)
                        ? $"The job \"{job.Title}\" is no longer open, so your application was closed and your scheduled interview was cancelled."
                        : $"The job \"{job.Title}\" is no longer open, so your application was closed.",
                    RelatedJobPostingId = job.Id,
                    IsRead = false,
                    CreatedAt = now
                });
            }
        }

        return (open.Count, open.Select(application => application.Candidate.UserId).Distinct().ToList());
    }
}
