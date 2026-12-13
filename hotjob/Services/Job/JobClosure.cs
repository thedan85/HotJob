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

    /// <summary>Admin remove path: rejects the caller-supplied (freshly re-queried in-tx) applications and returns affected candidate user ids.</summary>
    public static Task<(int Rejected, List<string> CandidateUserIds)> RejectOpenApplicationsForAdminAsync(
        ApplicationDbContext dbContext,
        JobPosting job,
        IReadOnlyList<Application> applications,
        string? actorUserId,
        string historyNote,
        DateTime now,
        CancellationToken cancellationToken) =>
        RejectOpenApplicationsCoreAsync(dbContext, job, applications, actorUserId, historyNote, now, cancellationToken);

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

        return (open.Count, open.Select(application => application.Candidate.UserId).Distinct().ToList());
    }
}
