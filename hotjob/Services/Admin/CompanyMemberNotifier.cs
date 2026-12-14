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
    /// The one company-audience definition: employer rows that are still active, whose
    /// user account is active, and whose membership is Active. Pending/Rejected members
    /// and deactivated rows or accounts never receive company-audience notices.
    /// Owner exception, deliberately narrow: when <paramref name="includeLimboOwners"/>
    /// is set — company decisions only (CompanyAdminService approve/reject/suspend/
    /// reactivate) — an owner row (IsOwner) also receives the notice while its membership
    /// is still limbo (Pending/Rejected), because the owner is accountable for the
    /// company decision itself. Every other audience (application notices carrying
    /// candidate name/resume title, job notices, broadcasts, erasure notices) passes
    /// <c>false</c>: a Pending owner is barred from employer actions and must not
    /// receive candidate PII or general announcements.
    /// </summary>
    public static IQueryable<string> CompanyRecipientQuery(
        ApplicationDbContext dbContext, int companyId, bool includeLimboOwners = false) =>
        dbContext.Employers
            .Where(employer => employer.CompanyProfileId == companyId
                && employer.IsActive
                && (employer.MembershipStatus == MembershipStatus.Active
                    || (includeLimboOwners && employer.IsOwner))
                && dbContext.Users.Any(user => user.Id == employer.UserId && user.IsActive))
            .Select(employer => employer.UserId);

    /// <summary>Distinct recipient user ids for <paramref name="companyId"/>, per <see cref="CompanyRecipientQuery"/>.</summary>
    public static async Task<List<string>> ResolveCompanyRecipientIdsAsync(
        ApplicationDbContext dbContext,
        int companyId,
        CancellationToken cancellationToken,
        bool includeLimboOwners = false) =>
        (await CompanyRecipientQuery(dbContext, companyId, includeLimboOwners)
            .ToListAsync(cancellationToken))
        .Distinct(StringComparer.Ordinal)
        .ToList();

    /// <summary>Stages one notification for a single known recipient; the caller saves.</summary>
    public static void StageForUser(
        ApplicationDbContext dbContext,
        string userId,
        string kind,
        string title,
        string content,
        int? relatedJobId,
        DateTime now)
    {
        dbContext.Notifications.Add(new Notification
        {
            UserId = userId,
            Title = NotificationText.Title(title),
            Content = NotificationText.Content(content),
            Kind = kind,
            RelatedJobPostingId = relatedJobId,
            IsRead = false,
            CreatedAt = now
        });
    }

    /// <summary>
    /// Stages one notification per company recipient (see <see cref="CompanyRecipientQuery"/>).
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
        var recipientIds = await ResolveCompanyRecipientIdsAsync(dbContext, companyId, cancellationToken);

        foreach (var recipientId in recipientIds)
            StageForUser(dbContext, recipientId, kind, title, content, relatedJobId, now);

        return (recipientIds.Count, recipientIds);
    }
}
