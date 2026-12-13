using hotjob.Data;
using hotjob.Models;
using hotjob.Models.Users;
using hotjob.Services.Notifications;
using Microsoft.EntityFrameworkCore;

namespace hotjob.Services.Admin;

/// <summary>Tells a company's employers about an admin decision through their in-app inbox.</summary>
internal static class CompanyMemberNotifier
{
    /// <summary>
    /// Stages one notification per Active, non-deactivated membership (pending/rejected members are not told).
    /// Changes are only staged; the caller saves.
    /// </summary>
    public static async Task<int> StageForActiveMembersAsync(
        ApplicationDbContext dbContext,
        int companyId,
        string kind,
        string title,
        string content,
        int? relatedJobId,
        DateTime now,
        CancellationToken cancellationToken) =>
        (await StageForActiveMembersCoreAsync(dbContext, companyId, kind, title, content, relatedJobId, now, cancellationToken)).Count;

    /// <summary>Same staging as <see cref="StageForActiveMembersAsync"/>, also returning the recipient user ids staged in this call.</summary>
    public static Task<(int Count, List<string> Recipients)> StageForActiveMembersWithRecipientsAsync(
        ApplicationDbContext dbContext,
        int companyId,
        string kind,
        string title,
        string content,
        int? relatedJobId,
        DateTime now,
        CancellationToken cancellationToken) =>
        StageForActiveMembersCoreAsync(dbContext, companyId, kind, title, content, relatedJobId, now, cancellationToken);

    private static async Task<(int Count, List<string> Recipients)> StageForActiveMembersCoreAsync(
        ApplicationDbContext dbContext,
        int companyId,
        string kind,
        string title,
        string content,
        int? relatedJobId,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var recipientIds = await dbContext.Employers
            .Where(employer => employer.CompanyProfileId == companyId
                && employer.MembershipStatus == MembershipStatus.Active
                && employer.IsActive
                && dbContext.Users.Any(user => user.Id == employer.UserId && user.IsActive))
            .Select(employer => employer.UserId)
            .Distinct()
            .ToListAsync(cancellationToken);

        content = NotificationText.Content(content);

        foreach (var recipientId in recipientIds)
        {
            dbContext.Notifications.Add(new Notification
            {
                UserId = recipientId,
                Title = title,
                Content = content,
                Kind = kind,
                RelatedJobPostingId = relatedJobId,
                IsRead = false,
                CreatedAt = now
            });
        }

        return (recipientIds.Count, recipientIds);
    }
}
