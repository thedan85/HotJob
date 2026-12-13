using hotjob.Data;
using hotjob.DTOs.Admin;
using hotjob.DTOs.Common;
using hotjob.Models;
using hotjob.Models.Admin;
using hotjob.Models.Users;
using hotjob.Services.Common;
using hotjob.Services.Notifications;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace hotjob.Services.Admin;

public sealed class EmployerAdminService(
    ApplicationDbContext dbContext,
    IAdminAuditService auditService,
    ILogger<EmployerAdminService> logger,
    TimeProvider timeProvider,
    INotificationBroadcaster? broadcaster = null) : IEmployerAdminService
{
    private const int MaxReasonLength = 500;

    public async Task<ServiceResult<PagedResponse<EmployerListItemDto>>> ListAsync(
        int page = 1,
        int pageSize = 20,
        string? search = null,
        MembershipStatus? status = null,
        CancellationToken cancellationToken = default)
    {
        page = Math.Max(page, 1);
        pageSize = Math.Clamp(pageSize, 1, 100);

        var query = dbContext.Employers.AsNoTracking();

        if (status.HasValue)
        {
            query = query.Where(e => e.MembershipStatus == status.Value);
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = SqlLike.Contains(search.Trim());
            query = query.Where(e =>
                EF.Functions.Like(e.FullName, term, SqlLike.EscapeCharacter) ||
                (e.User.Email != null && EF.Functions.Like(e.User.Email, term, SqlLike.EscapeCharacter)) ||
                EF.Functions.Like(e.Company.CompanyName, term, SqlLike.EscapeCharacter));
        }

        var total = await query.CountAsync(cancellationToken);
        var items = await query
            .OrderByDescending(e => e.JoinedAt)
            .ThenByDescending(e => e.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(e => new EmployerListItemDto(
                e.Id,
                e.UserId,
                e.FullName,
                e.Position,
                e.IsOwner,
                e.MembershipStatus.ToString(),
                e.IsActive,
                e.DeactivatedAt,
                e.User.Email,
                e.CompanyProfileId,
                e.Company.CompanyName))
            .ToListAsync(cancellationToken);

        return ServiceResult<PagedResponse<EmployerListItemDto>>.Ok(new PagedResponse<EmployerListItemDto>
        {
            Items = items,
            TotalCount = total,
            Page = page,
            PageSize = pageSize
        });
    }

    public Task<ServiceResult<PagedResponse<EmployerListItemDto>>> ListPendingAsync(
        int page = 1,
        int pageSize = 20,
        string? search = null,
        CancellationToken cancellationToken = default) =>
        ListAsync(page, pageSize, search, MembershipStatus.Pending, cancellationToken);

    public async Task<ServiceResult<EmployerDetailDto>> GetDetailAsync(
        int employerId,
        CancellationToken cancellationToken = default)
    {
        var employer = await dbContext.Employers
            .AsNoTracking()
            .Include(e => e.Company)
            .Include(e => e.User)
            .FirstOrDefaultAsync(e => e.Id == employerId, cancellationToken);

        return employer is null
            ? ServiceResult<EmployerDetailDto>.Fail(ServiceErrorType.NotFound, "Employer not found.")
            : ServiceResult<EmployerDetailDto>.Ok(ToDetail(employer));
    }

    public async Task<ServiceResult<EmployerDetailDto>> GetByUserIdAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        var employer = await dbContext.Employers
            .AsNoTracking()
            .Include(e => e.Company)
            .Include(e => e.User)
            .FirstOrDefaultAsync(e => e.UserId == userId, cancellationToken);

        return employer is null
            ? ServiceResult<EmployerDetailDto>.Fail(ServiceErrorType.NotFound, "Employer not found.")
            : ServiceResult<EmployerDetailDto>.Ok(ToDetail(employer));
    }

    public async Task<ServiceResult> ApproveAsync(
        int employerId,
        string adminUserId,
        CancellationToken cancellationToken = default)
    {
        AdminWriteTransaction.EnsureNone(dbContext);
        var employer = await FindSnapshotAsync(employerId, cancellationToken);
        if (employer is null)
            return ServiceResult.Fail(ServiceErrorType.NotFound, "Employer not found.");
        if (employer.MembershipStatus != MembershipStatus.Pending)
            return ServiceResult.Fail(ServiceErrorType.Conflict, $"Only pending employers can be approved (current status: {employer.MembershipStatus}).");
        if (!employer.IsActive)
            return ServiceResult.Fail(ServiceErrorType.Conflict, "Employer is deactivated; reactivate before approving.");

        var companyName = employer.Company?.CompanyName ?? string.Empty;
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var result = await ApplyDecisionAsync(
            employer,
            now,
            ct => dbContext.Employers
                .Where(row => row.Id == employerId
                    && row.MembershipStatus == employer.MembershipStatus
                    && row.IsActive == employer.IsActive)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(row => row.MembershipStatus, MembershipStatus.Active),
                    ct),
            AuditActions.EmployerApprove,
            $"Approved employer '{employer.FullName}' for '{companyName}'.",
            NotificationKinds.MembershipApproved,
            NotificationText.Title($"Membership for '{companyName}' approved"),
            NotificationText.Content($"Your membership for '{companyName}' was approved."),
            cancellationToken);

        if (result.Success)
            logger.LogInformation("Admin {AdminId} approved employer {EmployerId}.", adminUserId, employerId);
        return result;
    }

    public async Task<ServiceResult> RejectAsync(
        int employerId,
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

        var employer = await FindSnapshotAsync(employerId, cancellationToken);
        if (employer is null)
            return ServiceResult.Fail(ServiceErrorType.NotFound, "Employer not found.");
        if (employer.MembershipStatus != MembershipStatus.Pending)
            return ServiceResult.Fail(ServiceErrorType.Conflict, $"Only pending employers can be rejected (current status: {employer.MembershipStatus}).");

        var companyName = employer.Company?.CompanyName ?? string.Empty;
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var result = await ApplyDecisionAsync(
            employer,
            now,
            ct => dbContext.Employers
                .Where(row => row.Id == employerId
                    && row.MembershipStatus == employer.MembershipStatus
                    && row.IsActive == employer.IsActive)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(row => row.MembershipStatus, MembershipStatus.Rejected)
                    .SetProperty(row => row.IsActive, false)
                    .SetProperty(row => row.DeactivatedAt, now)
                    .SetProperty(row => row.DeactivatedByAdminId, adminUserId)
                    .SetProperty(row => row.DeactivationReason, trimmed),
                    ct),
            AuditActions.EmployerReject,
            $"Rejected employer '{employer.FullName}' for '{companyName}': {trimmed}",
            NotificationKinds.MembershipRejected,
            NotificationText.Title($"Membership for '{companyName}' rejected"),
            NotificationText.Content($"Your membership for '{companyName}' was rejected. Reason: {trimmed}"),
            cancellationToken);

        // The reason is private: it stays in the audit entry and the recipient message.
        if (result.Success)
            logger.LogInformation("Admin {AdminId} rejected employer {EmployerId}.", adminUserId, employerId);
        return result;
    }

    public async Task<ServiceResult> DeactivateAsync(
        int employerId,
        string adminUserId,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        AdminWriteTransaction.EnsureNone(dbContext);
        var trimmed = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
        if (trimmed?.Length > MaxReasonLength)
            return ServiceResult.Fail(ServiceErrorType.Validation, $"The reason must be at most {MaxReasonLength} characters.");

        var employer = await FindAsync(employerId, cancellationToken);
        if (employer is null)
            return ServiceResult.Fail(ServiceErrorType.NotFound, "Employer not found.");
        if (!employer.IsActive)
            return ServiceResult.Fail(ServiceErrorType.Conflict, "Employer is already deactivated.");

        var recipientActive = await dbContext.Users.AsNoTracking()
            .AnyAsync(user => user.Id == employer.UserId && user.IsActive, cancellationToken);
        var now = DateTime.UtcNow;
        await AdminWriteTransaction.RunAsync(dbContext, async () =>
        {
            employer.IsActive = false;
            employer.DeactivatedAt = now;
            employer.DeactivatedByAdminId = adminUserId;
            employer.DeactivationReason = trimmed;
            if (recipientActive)
            {
                dbContext.Notifications.Add(new Notification
                {
                    UserId = employer.UserId,
                    Title = "Account deactivated",
                    Content = trimmed is null
                        ? "Your employer account was deactivated by an administrator."
                        : $"Your employer account was deactivated by an administrator. Reason: {trimmed}",
                    Kind = NotificationKinds.EmployerDeactivated,
                    IsRead = false,
                    CreatedAt = now
                });
            }
            await dbContext.SaveChangesAsync(cancellationToken);

            await auditService.LogAsync(
                AuditActions.EmployerDeactivate,
                AuditTargetTypes.Employer,
                employer.Id.ToString(),
                trimmed is null
                    ? $"Deactivated employer '{employer.FullName}'."
                    : $"Deactivated employer '{employer.FullName}': {trimmed}");
        }, cancellationToken);

        if (recipientActive && broadcaster is not null)
            await broadcaster.NotifyAsync(employer.UserId, "Account deactivated", cancellationToken);

        logger.LogInformation("Admin {AdminId} deactivated employer {EmployerId}.", adminUserId, employerId);
        return ServiceResult.Ok();
    }

    public async Task<ServiceResult> ReactivateAsync(
        int employerId,
        string adminUserId,
        CancellationToken cancellationToken = default)
    {
        AdminWriteTransaction.EnsureNone(dbContext);
        var employer = await FindAsync(employerId, cancellationToken);
        if (employer is null)
            return ServiceResult.Fail(ServiceErrorType.NotFound, "Employer not found.");
        // A rejected request is stored as deactivated with the rejection reason; "reactivating" it
        // would erase that reason and leave a Rejected-but-active membership.
        if (employer.MembershipStatus == MembershipStatus.Rejected)
            return ServiceResult.Fail(ServiceErrorType.Conflict, "A rejected membership cannot be reactivated.");
        if (employer.IsActive)
            return ServiceResult.Fail(ServiceErrorType.Conflict, "Employer is already active.");

        var recipientActive = await dbContext.Users.AsNoTracking()
            .AnyAsync(user => user.Id == employer.UserId && user.IsActive, cancellationToken);
        var now = DateTime.UtcNow;
        await AdminWriteTransaction.RunAsync(dbContext, async () =>
        {
            employer.IsActive = true;
            employer.DeactivatedAt = null;
            employer.DeactivatedByAdminId = null;
            employer.DeactivationReason = null;
            if (recipientActive)
            {
                dbContext.Notifications.Add(new Notification
                {
                    UserId = employer.UserId,
                    Title = "Account reactivated",
                    Content = "Your employer account was reactivated by an administrator.",
                    Kind = NotificationKinds.EmployerReactivated,
                    IsRead = false,
                    CreatedAt = now
                });
            }
            await dbContext.SaveChangesAsync(cancellationToken);

            await auditService.LogAsync(
                AuditActions.EmployerReactivate,
                AuditTargetTypes.Employer,
                employer.Id.ToString(),
                $"Reactivated employer '{employer.FullName}'.");
        }, cancellationToken);

        if (recipientActive && broadcaster is not null)
            await broadcaster.NotifyAsync(employer.UserId, "Account reactivated", cancellationToken);

        logger.LogInformation("Admin {AdminId} reactivated employer {EmployerId}.", adminUserId, employerId);
        return ServiceResult.Ok();
    }

    private async Task<ServiceResult> ApplyDecisionAsync(
        hotjob.Models.Users.Employer original,
        DateTime now,
        Func<CancellationToken, Task<int>> writeEmployer,
        string auditAction,
        string auditDetail,
        string kind,
        string title,
        string content,
        CancellationToken cancellationToken)
    {
        // The affected user remains the recipient even when this profile becomes inactive.
        var recipientActive = await dbContext.Users.AsNoTracking()
            .AnyAsync(user => user.Id == original.UserId && user.IsActive, cancellationToken);

        var lostRace = false;
        try
        {
            await AdminWriteTransaction.RunAsync(dbContext, async () =>
            {
                // Zero rows means another decision won the state race. Fail inside the
                // callback so the shared helper rolls back and clears tracking.
                if (await writeEmployer(cancellationToken) == 0)
                {
                    lostRace = true;
                    throw new DbUpdateConcurrencyException("Employer changed concurrently.");
                }

                // A caller may already track this employer with stale in-memory values.
                // Refresh only that entry; unrelated tracked entities are untouched.
                var trackedEmployer = dbContext.ChangeTracker.Entries<hotjob.Models.Users.Employer>()
                    .FirstOrDefault(entry => entry.Entity.Id == original.Id);
                if (trackedEmployer is not null)
                    await trackedEmployer.ReloadAsync(cancellationToken);

                if (recipientActive)
                {
                    dbContext.Notifications.Add(new Notification
                    {
                        UserId = original.UserId,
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
                    AuditTargetTypes.Employer,
                    original.Id.ToString(),
                    auditDetail);
            }, cancellationToken);
        }
        catch (DbUpdateConcurrencyException) when (lostRace)
        {
            // Mapped only after RunAsync confirms rollback; no push for lost races.
            return ServiceResult.Fail(ServiceErrorType.Conflict, "Employer changed concurrently.");
        }

        if (recipientActive && broadcaster is not null)
            await broadcaster.NotifyAsync(original.UserId, title, cancellationToken);

        return ServiceResult.Ok();
    }

    private Task<hotjob.Models.Users.Employer?> FindAsync(int employerId, CancellationToken cancellationToken) =>
        dbContext.Employers
            .Include(e => e.Company)
            .FirstOrDefaultAsync(e => e.Id == employerId, cancellationToken);

    // Detached snapshot: content and guards use the original values, and a later
    // caller on this context cannot overwrite the conditional write with stale state.
    private Task<hotjob.Models.Users.Employer?> FindSnapshotAsync(int employerId, CancellationToken cancellationToken) =>
        dbContext.Employers
            .AsNoTracking()
            .Include(e => e.Company)
            .FirstOrDefaultAsync(e => e.Id == employerId, cancellationToken);

    private static EmployerDetailDto ToDetail(hotjob.Models.Users.Employer employer) => new(
        employer.Id,
        employer.UserId,
        employer.User.Email ?? string.Empty,
        employer.FullName,
        employer.Position,
        employer.IsOwner,
        employer.MembershipStatus.ToString(),
        employer.IsActive,
        employer.JoinedAt,
        employer.DeactivatedAt,
        employer.DeactivationReason,
        employer.CompanyProfileId,
        employer.Company?.CompanyName);
}
