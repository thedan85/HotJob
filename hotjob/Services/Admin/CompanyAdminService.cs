using System.Data;
using hotjob.Data;
using hotjob.DTOs.Admin;
using hotjob.DTOs.Common;
using hotjob.Models;
using hotjob.Models.Admin;
using hotjob.Models.Application;
using hotjob.Models.Users;
using hotjob.Services.Billing;
using hotjob.Services.Common;
using hotjob.Services.Job;
using hotjob.Services.Notifications;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace hotjob.Services.Admin;

public sealed class CompanyAdminService(
    ApplicationDbContext dbContext,
    IAdminAuditService auditService,
    ILogger<CompanyAdminService> logger,
    TimeProvider timeProvider,
    INotificationBroadcaster? broadcaster = null,
    IEntitlementService? entitlementService = null) : ICompanyAdminService
{
    private const int RecentJobCount = 20;
    private const int HistoryCount = 20;

    private readonly IEntitlementService entitlements =
        entitlementService ?? new EntitlementService(dbContext, TimeProvider.System);

    private const int MaxReasonLength = 500;

    public async Task<ServiceResult<PagedResponse<CompanyListItemDto>>> ListAsync(
        int page = 1,
        int pageSize = 20,
        string? search = null,
        CompanyStatus? status = null,
        CancellationToken cancellationToken = default)
    {
        page = Math.Max(page, 1);
        pageSize = Math.Clamp(pageSize, 1, 100);

        var query = dbContext.CompanyProfiles.AsNoTracking();

        if (status.HasValue)
        {
            query = query.Where(c => c.Status == status.Value);
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = SqlLike.Contains(search);
            query = query.Where(c =>
                EF.Functions.Like(c.CompanyName, term, SqlLike.EscapeCharacter) ||
                (c.Industry != null && EF.Functions.Like(c.Industry, term, SqlLike.EscapeCharacter)) ||
                (c.Location != null && EF.Functions.Like(c.Location, term, SqlLike.EscapeCharacter)));
        }

        var total = await query.CountAsync(cancellationToken);
        var items = await query
            // Pending first so the review queue is always on page 1, then alphabetical.
            .OrderBy(c => c.Status == CompanyStatus.Pending ? 0 : 1)
            .ThenBy(c => c.CompanyName)
            .ThenBy(c => c.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(c => new CompanyListItemDto(
                c.Id,
                c.CompanyName,
                c.Industry,
                c.Location,
                c.LogoUrl,
                c.Status.ToString(),
                c.RejectionReason,
                c.VerifiedAt,
                c.IsActive,
                c.Employers.Count))
            .ToListAsync(cancellationToken);

        return ServiceResult<PagedResponse<CompanyListItemDto>>.Ok(new PagedResponse<CompanyListItemDto>
        {
            Items = items,
            TotalCount = total,
            Page = page,
            PageSize = pageSize
        });
    }

    public Task<ServiceResult<PagedResponse<CompanyListItemDto>>> ListPendingAsync(
        int page = 1,
        int pageSize = 20,
        string? search = null,
        CancellationToken cancellationToken = default) =>
        ListAsync(page, pageSize, search, CompanyStatus.Pending, cancellationToken);

    public async Task<ServiceResult<AdminCompanyOverviewDto>> GetOverviewAsync(
        int companyId,
        CancellationToken cancellationToken = default)
    {
        var detail = await GetDetailAsync(companyId, cancellationToken);
        if (!detail.Success || detail.Data is null)
            return ServiceResult<AdminCompanyOverviewDto>.Fail(detail.ErrorType ?? ServiceErrorType.NotFound, detail.Errors);

        var entitlement = await entitlements.GetForCompanyAsync(companyId, isOwner: true, cancellationToken);
        var plan = entitlement is null
            ? null
            : new AdminCompanyPlanDto(
                entitlement.PlanCode,
                entitlement.PlanName,
                entitlement.JobQuota,
                entitlement.ActiveJobCount,
                entitlement.PlanExpiresAt);

        var members = await dbContext.Employers
            .AsNoTracking()
            .Where(employer => employer.CompanyProfileId == companyId)
            .OrderByDescending(employer => employer.IsOwner)
            .ThenBy(employer => employer.JoinedAt)
            .Select(employer => new AdminCompanyMemberDto(
                employer.Id,
                employer.UserId,
                employer.FullName,
                employer.User.Email ?? string.Empty,
                employer.Position,
                employer.MembershipStatus.ToString(),
                employer.IsOwner,
                employer.IsActive,
                employer.JoinedAt))
            .ToListAsync(cancellationToken);

        var jobs = dbContext.JobPostings.AsNoTracking().Where(job => job.CompanyProfileId == companyId);
        var statusCounts = await jobs
            .GroupBy(job => job.Status)
            .Select(group => new { Status = group.Key, Count = group.Count() })
            .ToListAsync(cancellationToken);
        var jobCounts = statusCounts
            .OrderBy(row => row.Status)
            .Select(row => new AdminJobStatusCountDto(row.Status.ToString(), row.Count))
            .ToList();

        var recentJobs = await jobs
            .OrderByDescending(job => job.CreatedAt)
            .ThenByDescending(job => job.Id)
            .Take(RecentJobCount)
            .Select(job => new AdminCompanyJobDto(
                job.Id,
                job.Title,
                job.Status.ToString(),
                job.CreatedAt,
                job.Applications.Count,
                job.ModeratedAt != null))
            .ToListAsync(cancellationToken);

        var reviews = dbContext.Reviews.AsNoTracking()
            .Where(review => review.CompanyProfileId == companyId && !review.IsDeleted);
        var reviewCount = await reviews.CountAsync(cancellationToken);
        double? averageRating = reviewCount == 0
            ? null
            : Math.Round(await reviews.AverageAsync(review => (double)review.RatingScore, cancellationToken), 2);

        var target = companyId.ToString();
        var history = await dbContext.AdminAuditLogs
            .AsNoTracking()
            .Where(log => log.TargetType == AuditTargetTypes.Company && log.TargetId == target)
            .OrderByDescending(log => log.CreatedAt)
            .ThenByDescending(log => log.Id)
            .Take(HistoryCount)
            .Select(log => new AdminAuditLogDto(
                log.Id, log.CreatedAt, log.AdminUserId, log.AdminEmail, log.Action, log.TargetType, log.TargetId, log.Detail))
            .ToListAsync(cancellationToken);

        return ServiceResult<AdminCompanyOverviewDto>.Ok(new AdminCompanyOverviewDto(
            detail.Data,
            plan,
            members,
            jobCounts,
            recentJobs,
            reviewCount,
            averageRating,
            history));
    }

    public async Task<ServiceResult<CompanyDetailDto>> GetDetailAsync(
        int companyId,
        CancellationToken cancellationToken = default)
    {
        var company = await dbContext.CompanyProfiles
            .AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == companyId, cancellationToken);

        if (company is null)
            return ServiceResult<CompanyDetailDto>.Fail(ServiceErrorType.NotFound, "Company not found.");

        return ServiceResult<CompanyDetailDto>.Ok(new CompanyDetailDto(
            company.Id,
            company.CompanyName,
            company.Website,
            company.LogoUrl,
            company.Location,
            company.Industry,
            company.Scale.HasValue ? (int)company.Scale.Value : null,
            company.Description,
            company.Status.ToString(),
            company.RejectionReason,
            company.VerifiedAt,
            company.VerifiedByAdminId,
            company.IsActive,
            company.DeactivatedAt,
            null));
    }

    public async Task<ServiceResult> ApproveAsync(
        int companyId,
        string adminUserId,
        CancellationToken cancellationToken = default)
    {
        AdminWriteTransaction.EnsureNone(dbContext);
        var company = await FindAsync(companyId, cancellationToken);
        if (company is null)
            return ServiceResult.Fail(ServiceErrorType.NotFound, "Company not found.");
        if (company.Status == CompanyStatus.Approved)
            return ServiceResult.Fail(ServiceErrorType.Conflict, "Company is already approved.");

        var now = timeProvider.GetUtcNow().UtcDateTime;
        var name = company.CompanyName;
        var result = await ApplyDecisionAsync(
            company,
            now,
            ct => dbContext.CompanyProfiles
                .Where(row => row.Id == companyId
                    && row.Status == company.Status
                    && row.IsActive == company.IsActive)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(row => row.Status, CompanyStatus.Approved)
                    .SetProperty(row => row.VerifiedAt, now)
                    .SetProperty(row => row.VerifiedByAdminId, adminUserId)
                    .SetProperty(row => row.RejectionReason, (string?)null),
                    ct),
            AuditActions.CompanyApprove,
            $"Approved company '{name}'.",
            NotificationKinds.CompanyApproved,
            NotificationText.Title($"Company '{name}' approved"),
            NotificationText.Content(company.IsActive
                ? $"Company '{name}' was approved."
                : $"Company '{name}' was approved, but it is still suspended by an administrator, so its jobs stay hidden until it is reactivated."),
            cancellationToken);

        if (result.Success)
            logger.LogInformation("Admin {AdminId} approved company {CompanyId}.", adminUserId, companyId);
        return result;
    }

    public async Task<ServiceResult> RejectAsync(
        int companyId,
        string adminUserId,
        string reason,
        CancellationToken cancellationToken = default)
    {
        AdminWriteTransaction.EnsureNone(dbContext);
        var trimmed = reason?.Trim();
        if (string.IsNullOrEmpty(trimmed))
            return ServiceResult.Fail(ServiceErrorType.Validation, "A rejection reason is required.");
        if (trimmed.Length > MaxReasonLength)
            return ServiceResult.Fail(ServiceErrorType.Validation, $"The reason must be at most {MaxReasonLength} characters.");

        var company = await FindAsync(companyId, cancellationToken);
        if (company is null)
            return ServiceResult.Fail(ServiceErrorType.NotFound, "Company not found.");
        if (company.Status == CompanyStatus.Rejected)
            return ServiceResult.Fail(ServiceErrorType.Conflict, "Company is already rejected.");

        // Rejecting an Approved company revokes its approval (kept from the original admin flow).
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var name = company.CompanyName;
        var result = await ApplyDecisionAsync(
            company,
            now,
            ct => dbContext.CompanyProfiles
                .Where(row => row.Id == companyId
                    && row.Status == company.Status
                    && row.IsActive == company.IsActive)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(row => row.Status, CompanyStatus.Rejected)
                    .SetProperty(row => row.RejectionReason, trimmed)
                    .SetProperty(row => row.VerifiedAt, now)
                    .SetProperty(row => row.VerifiedByAdminId, adminUserId),
                    ct),
            AuditActions.CompanyReject,
            $"Rejected company '{name}': {trimmed}",
            NotificationKinds.CompanyRejected,
            NotificationText.Title($"Company '{name}' rejected"),
            NotificationText.Content($"Company '{name}' was rejected. Reason: {trimmed}"),
            cancellationToken,
            closureHistoryNote: ApplicationHistoryNotes.CompanyRejectedByAdmin,
            closureActorUserId: adminUserId);

        // The reason is private: it stays in the audit entry and the recipient message.
        if (result.Success)
            logger.LogInformation("Admin {AdminId} rejected company {CompanyId}.", adminUserId, companyId);
        return result;
    }

    public async Task<ServiceResult> DeactivateAsync(
        int companyId,
        string adminUserId,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        AdminWriteTransaction.EnsureNone(dbContext);
        var trimmed = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
        if (trimmed?.Length > MaxReasonLength)
            return ServiceResult.Fail(ServiceErrorType.Validation, $"The reason must be at most {MaxReasonLength} characters.");

        var company = await FindAsync(companyId, cancellationToken);
        if (company is null)
            return ServiceResult.Fail(ServiceErrorType.NotFound, "Company not found.");
        if (!company.IsActive)
            return ServiceResult.Fail(ServiceErrorType.Conflict, "Company is already deactivated.");

        var now = timeProvider.GetUtcNow().UtcDateTime;
        var name = company.CompanyName;
        var result = await ApplyDecisionAsync(
            company,
            now,
            ct => dbContext.CompanyProfiles
                .Where(row => row.Id == companyId
                    && row.Status == company.Status
                    && row.IsActive == company.IsActive)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(row => row.IsActive, false)
                    .SetProperty(row => row.DeactivatedAt, now)
                    .SetProperty(row => row.DeactivatedByAdminId, adminUserId),
                    ct),
            AuditActions.CompanyDeactivate,
            // CompanyProfile has no reason column; the audit entry is where the reason is kept.
            trimmed is null
                ? $"Deactivated company '{name}'."
                : $"Deactivated company '{name}': {trimmed}",
            NotificationKinds.CompanySuspended,
            NotificationText.Title($"Company '{name}' suspended"),
            NotificationText.Content(trimmed is null
                ? $"Company '{name}' was suspended."
                : $"Company '{name}' was suspended. Reason: {trimmed}"),
            cancellationToken,
            closureHistoryNote: ApplicationHistoryNotes.CompanyDeactivatedByAdmin,
            closureActorUserId: adminUserId);

        if (result.Success)
            logger.LogInformation("Admin {AdminId} deactivated company {CompanyId}.", adminUserId, companyId);
        return result;
    }

    public async Task<ServiceResult> ReactivateAsync(
        int companyId,
        string adminUserId,
        CancellationToken cancellationToken = default)
    {
        AdminWriteTransaction.EnsureNone(dbContext);
        var company = await FindAsync(companyId, cancellationToken);
        if (company is null)
            return ServiceResult.Fail(ServiceErrorType.NotFound, "Company not found.");
        if (company.IsActive)
            return ServiceResult.Fail(ServiceErrorType.Conflict, "Company is already active.");

        var now = timeProvider.GetUtcNow().UtcDateTime;
        var name = company.CompanyName;
        var result = await ApplyDecisionAsync(
            company,
            now,
            ct => dbContext.CompanyProfiles
                .Where(row => row.Id == companyId
                    && row.Status == company.Status
                    && row.IsActive == company.IsActive)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(row => row.IsActive, true)
                    .SetProperty(row => row.DeactivatedAt, (DateTime?)null)
                    .SetProperty(row => row.DeactivatedByAdminId, (string?)null),
                    ct),
            AuditActions.CompanyReactivate,
            $"Reactivated company '{name}'.",
            NotificationKinds.CompanyReactivated,
            NotificationText.Title($"Company '{name}' reactivated"),
            NotificationText.Content($"Company '{name}' was reactivated."),
            cancellationToken);

        if (result.Success)
            logger.LogInformation("Admin {AdminId} reactivated company {CompanyId}.", adminUserId, companyId);
        return result;
    }

    private async Task<ServiceResult> ApplyDecisionAsync(
        CompanyProfile original,
        DateTime now,
        Func<CancellationToken, Task<int>> writeCompany,
        string auditAction,
        string auditDetail,
        string kind,
        string title,
        string content,
        CancellationToken cancellationToken,
        string? closureHistoryNote = null,
        string? closureActorUserId = null)
    {
        // Resolve the audience before the write: suspension and rejection must not
        // filter out the very members the decision affects. Dedupe by ordinal id.
        var recipients = (await dbContext.Employers
                .AsNoTracking()
                .Where(employer => employer.CompanyProfileId == original.Id
                    && employer.IsActive
                    && (employer.IsOwner || employer.MembershipStatus == MembershipStatus.Active)
                    && dbContext.Users.Any(user => user.Id == employer.UserId && user.IsActive))
                .Select(employer => employer.UserId)
                .ToListAsync(cancellationToken))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var candidateIds = new List<string>();
        var lostRace = false;
        try
        {
            await AdminWriteTransaction.RunAsync(dbContext, async () =>
            {
                // Zero rows means another admin won the state race. Fail inside the
                // callback so the shared helper rolls back and clears tracking.
                if (await writeCompany(cancellationToken) == 0)
                {
                    lostRace = true;
                    throw new DbUpdateConcurrencyException("Company changed concurrently.");
                }

                // A caller may already track this company with stale in-memory values.
                // Refresh only that entry: otherwise the audit SaveChanges below would
                // overwrite the guarded write. Unrelated tracked entities are untouched.
                var trackedCompany = dbContext.ChangeTracker.Entries<CompanyProfile>()
                    .FirstOrDefault(entry => entry.Entity.Id == original.Id);
                if (trackedCompany is not null)
                    await trackedCompany.ReloadAsync(cancellationToken);

                if (closureHistoryNote is not null)
                {
                    // Rejecting/suspending the company takes its jobs off the market: close
                    // their open applications (and scheduled interviews) in this transaction.
                    // The helper locks all company job rows first, so an application landing
                    // concurrently cannot survive the company decision.
                    candidateIds = await JobClosure.RejectOpenApplicationsForCompanyAsync(
                        dbContext, original.Id, closureActorUserId, closureHistoryNote, now, cancellationToken);
                }

                foreach (var userId in recipients)
                {
                    dbContext.Notifications.Add(new Notification
                    {
                        UserId = userId,
                        Title = title,
                        Content = content,
                        Kind = kind,
                        IsRead = false,
                        CreatedAt = now
                    });
                }
                await dbContext.SaveChangesAsync(cancellationToken);

                await auditService.LogAsync(
                    auditAction,
                    AuditTargetTypes.Company,
                    original.Id.ToString(),
                    auditDetail);
            }, cancellationToken,
            // READ COMMITTED so the cascade's post-lock application projection sees rows an
            // ApplyAsync committed while waiting for a job lock, not a stale REPEATABLE READ view.
            closureHistoryNote is null ? null : IsolationLevel.ReadCommitted);
        }
        catch (DbUpdateConcurrencyException) when (lostRace)
        {
            // Mapped only after RunAsync confirms rollback; no push for lost races.
            return ServiceResult.Fail(ServiceErrorType.Conflict, "Company changed concurrently.");
        }

        if (broadcaster is not null)
        {
            foreach (var userId in recipients)
                await broadcaster.NotifyAsync(userId, title, cancellationToken);
            foreach (var userId in candidateIds)
                await broadcaster.NotifyAsync(userId, "Application closed", cancellationToken);
        }

        return ServiceResult.Ok();
    }

    // Detached snapshot: content and guards use the original values, and a later
    // caller on this context cannot overwrite the conditional write with stale state.
    private Task<CompanyProfile?> FindAsync(int companyId, CancellationToken cancellationToken) =>
        dbContext.CompanyProfiles.AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == companyId, cancellationToken);
}
