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
    /// per-application conditional update (<c>Id + CurrentStatus == reloaded status</c>) executed in the
    /// caller's transaction, so an application withdrawn since the reload is skipped instead of being
    /// overwritten by a tracked PK update. Only actually-rejected applications get history, a candidate
    /// notification and interview cancellation. Returns affected candidate user ids.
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
        foreach (var application in applications.Where(row => OpenStatuses.Contains(row.CurrentStatus)))
        {
            var expectedStatus = application.CurrentStatus;
            var updated = await dbContext.Applications
                .Where(row => row.Id == application.Id && row.CurrentStatus == expectedStatus)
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

    /// <summary>Applies <see cref="RejectOpenApplicationsForJobAsync"/> to each job; returns distinct candidate user ids notified.</summary>
    public static async Task<List<string>> RejectOpenApplicationsForJobsAsync(
        ApplicationDbContext dbContext,
        IReadOnlyList<JobPosting> jobs,
        string? actorUserId,
        string historyNote,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var candidateUserIds = new List<string>();
        foreach (var job in jobs)
        {
            var result = await RejectOpenApplicationsForJobAsync(
                dbContext, job, actorUserId, historyNote, now, cancellationToken);
            candidateUserIds.AddRange(result.CandidateUserIds);
        }
        return candidateUserIds.Distinct(StringComparer.Ordinal).ToList();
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
