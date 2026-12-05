using hotjob.Data;
using hotjob.DTOs.Admin;
using hotjob.Models;
using hotjob.Models.Admin;
using hotjob.Models.Users;
using hotjob.Services.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace hotjob.Services.Admin;

/// <summary>Admin announcements delivered to users' in-app notification inbox.</summary>
public interface IAdminAnnouncementService
{
    /// <summary>How many active accounts the audience currently reaches (preview before sending).</summary>
    Task<ServiceResult<int>> CountRecipientsAsync(
        BroadcastAudience audience, int? companyId, CancellationToken cancellationToken = default);

    /// <summary>Creates one <c>Broadcast</c> notification per recipient, in batches, in one transaction.</summary>
    Task<ServiceResult<AdminBroadcastResultDto>> SendAsync(
        AdminBroadcastRequest request, CancellationToken cancellationToken = default);
}

public sealed class AdminAnnouncementService(
    ApplicationDbContext dbContext,
    IAdminAuditService auditService,
    ILogger<AdminAnnouncementService> logger,
    TimeProvider? timeProvider = null) : IAdminAnnouncementService
{
    public const int BatchSize = 500;
    private const int MaxTitleLength = 200;
    private const int MaxContentLength = 2000;

    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;

    public async Task<ServiceResult<int>> CountRecipientsAsync(
        BroadcastAudience audience,
        int? companyId,
        CancellationToken cancellationToken = default)
    {
        var recipients = await RecipientsAsync(audience, companyId, cancellationToken);
        return recipients.Success
            ? ServiceResult<int>.Ok(await recipients.Data!.CountAsync(cancellationToken))
            : ServiceResult<int>.Fail(recipients.ErrorType!.Value, recipients.Errors);
    }

    public async Task<ServiceResult<AdminBroadcastResultDto>> SendAsync(
        AdminBroadcastRequest request,
        CancellationToken cancellationToken = default)
    {
        AdminWriteTransaction.EnsureNone(dbContext);
        ArgumentNullException.ThrowIfNull(request);

        var title = request.Title?.Trim() ?? string.Empty;
        var content = request.Content?.Trim() ?? string.Empty;
        var errors = new List<string>();
        if (title.Length == 0)
            errors.Add("A title is required.");
        if (title.Length > MaxTitleLength)
            errors.Add($"The title must be at most {MaxTitleLength} characters.");
        if (content.Length == 0)
            errors.Add("A message is required.");
        if (content.Length > MaxContentLength)
            errors.Add($"The message must be at most {MaxContentLength} characters.");
        if (errors.Count > 0)
            return ServiceResult<AdminBroadcastResultDto>.Fail(ServiceErrorType.Validation, errors);

        // Throws for non-admins before anything is read or written.
        var adminId = await auditService.GetRequiredAdminIdAsync();

        var recipients = await RecipientsAsync(request.Audience, request.CompanyId, cancellationToken);
        if (!recipients.Success)
            return ServiceResult<AdminBroadcastResultDto>.Fail(recipients.ErrorType!.Value, recipients.Errors);

        var userIds = await recipients.Data!.ToListAsync(cancellationToken);
        if (userIds.Count == 0)
            return ServiceResult<AdminBroadcastResultDto>.Fail(ServiceErrorType.Validation, "This audience has no active accounts.");

        var now = clock.GetUtcNow().UtcDateTime;
        await AdminWriteTransaction.RunAsync(dbContext, async () =>
        {
            foreach (var batch in userIds.Chunk(BatchSize))
            {
                dbContext.Notifications.AddRange(batch.Select(userId => new Notification
                {
                    UserId = userId,
                    Title = title,
                    Content = content,
                    Kind = NotificationKinds.Broadcast,
                    IsRead = false,
                    CreatedAt = now
                }));
                await dbContext.SaveChangesAsync(cancellationToken);
                // Keep memory flat for large audiences; nothing else is tracked here.
                dbContext.ChangeTracker.Clear();
            }

            await auditService.LogAsync(
                AuditActions.NotificationBroadcast,
                AuditTargetTypes.Broadcast,
                AudienceKey(request.Audience, request.CompanyId),
                $"Sent '{title}' to {userIds.Count} recipient(s).");
        }, cancellationToken);

        logger.LogInformation(
            "Admin {AdminId} broadcast a notification to {Count} users ({Audience}).",
            adminId, userIds.Count, AudienceKey(request.Audience, request.CompanyId));
        return ServiceResult<AdminBroadcastResultDto>.Ok(new AdminBroadcastResultDto(userIds.Count));
    }

    /// <summary>Distinct ids of the active accounts in the audience, as a query.</summary>
    private async Task<ServiceResult<IQueryable<string>>> RecipientsAsync(
        BroadcastAudience audience,
        int? companyId,
        CancellationToken cancellationToken)
    {
        var activeUsers = dbContext.Users.Where(user => user.IsActive);

        switch (audience)
        {
            case BroadcastAudience.All:
                return ServiceResult<IQueryable<string>>.Ok(InRoles(activeUsers, AppRoles.Candidate, AppRoles.Employer));
            case BroadcastAudience.Candidates:
                return ServiceResult<IQueryable<string>>.Ok(InRoles(activeUsers, AppRoles.Candidate));
            case BroadcastAudience.Employers:
                return ServiceResult<IQueryable<string>>.Ok(InRoles(activeUsers, AppRoles.Employer));
            case BroadcastAudience.Company:
                if (companyId is not { } id)
                    return ServiceResult<IQueryable<string>>.Fail(ServiceErrorType.Validation, "Choose a company.");
                if (!await dbContext.CompanyProfiles.AnyAsync(company => company.Id == id, cancellationToken))
                    return ServiceResult<IQueryable<string>>.Fail(ServiceErrorType.NotFound, "Company not found.");
                return ServiceResult<IQueryable<string>>.Ok(activeUsers
                    .Where(user => dbContext.Employers.Any(employer => employer.UserId == user.Id
                        && employer.CompanyProfileId == id
                        && employer.MembershipStatus == MembershipStatus.Active
                        && employer.IsActive))
                    .Select(user => user.Id));
            default:
                return ServiceResult<IQueryable<string>>.Fail(ServiceErrorType.Validation, "Unknown audience.");
        }
    }

    private IQueryable<string> InRoles(IQueryable<ApplicationUser> users, params string[] roles)
    {
        // A List, not the array: C# 14 binds array.Contains to the ReadOnlySpan overload, which EF Core 9 cannot translate.
        var roleNames = roles.ToList();
        return users
            .Where(user => dbContext.UserRoles.Any(userRole => userRole.UserId == user.Id
                && dbContext.Roles.Any(role => role.Id == userRole.RoleId && roleNames.Contains(role.Name!))))
            .Select(user => user.Id);
    }

    private static string AudienceKey(BroadcastAudience audience, int? companyId) =>
        audience == BroadcastAudience.Company ? $"Company:{companyId}" : audience.ToString();
}
