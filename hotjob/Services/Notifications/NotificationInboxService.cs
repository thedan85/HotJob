using hotjob.Data;
using hotjob.DTOs.Job;
using hotjob.DTOs.Notifications;
using hotjob.Models;
using hotjob.Services.Common;
using Microsoft.EntityFrameworkCore;

namespace hotjob.Services.Notifications;

/// <summary>
/// Shared inbox for every active signed-in account. Each operation owns and disposes
/// a fresh DI scope so background refreshes never share the circuit's DbContext.
/// </summary>
public sealed class NotificationInboxService(
    IServiceScopeFactory scopes,
    INotificationBroadcaster broadcaster) : INotificationInboxService
{
    private const string InvalidationTitle = "Inbox changed";

    public async Task<ServiceResult<PagedResponse<NotificationDto>>> ListAsync(
        string? userId,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userId))
            return ServiceResult<PagedResponse<NotificationDto>>.Fail(
                ServiceErrorType.Unauthorized, "Not signed in.");

        page = Math.Max(page, 1);
        pageSize = Math.Clamp(pageSize, 1, 100);

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        if (!await IsActiveUserAsync(db, userId, cancellationToken))
            return ServiceResult<PagedResponse<NotificationDto>>.Fail(
                ServiceErrorType.Unauthorized, "Account is not active.");

        var query = VisibleNotifications(db, userId);
        var total = await query.CountAsync(cancellationToken);
        var offset = (long)(page - 1) * pageSize;
        if (offset >= total)
        {
            return ServiceResult<PagedResponse<NotificationDto>>.Ok(new PagedResponse<NotificationDto>
            {
                TotalCount = total,
                Page = page,
                PageSize = pageSize
            });
        }

        var items = await query
            .OrderByDescending(notification => notification.CreatedAt)
            .ThenByDescending(notification => notification.Id)
            .Skip((int)offset)
            .Take(pageSize)
            .Select(notification => new NotificationDto(
                notification.Id,
                notification.Title,
                notification.Content,
                notification.IsRead,
                notification.CreatedAt,
                notification.Kind))
            .ToListAsync(cancellationToken);

        return ServiceResult<PagedResponse<NotificationDto>>.Ok(new PagedResponse<NotificationDto>
        {
            Items = items,
            TotalCount = total,
            Page = page,
            PageSize = pageSize
        });
    }

    public async Task<ServiceResult<int>> UnreadCountAsync(
        string? userId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userId))
            return ServiceResult<int>.Fail(ServiceErrorType.Unauthorized, "Not signed in.");

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        if (!await IsActiveUserAsync(db, userId, cancellationToken))
            return ServiceResult<int>.Fail(ServiceErrorType.Unauthorized, "Account is not active.");

        var unread = await VisibleNotifications(db, userId)
            .CountAsync(notification => !notification.IsRead, cancellationToken);

        return ServiceResult<int>.Ok(unread);
    }

    public async Task<ServiceResult<NotificationDto>> MarkReadAsync(
        string? userId,
        int notificationId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userId))
            return ServiceResult<NotificationDto>.Fail(ServiceErrorType.Unauthorized, "Not signed in.");

        NotificationDto? item;
        bool changed;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            if (!await IsActiveUserAsync(db, userId, cancellationToken))
                return ServiceResult<NotificationDto>.Fail(
                    ServiceErrorType.Unauthorized, "Account is not active.");

            changed = await VisibleNotifications(db, userId)
                .Where(notification => notification.Id == notificationId && !notification.IsRead)
                .ExecuteUpdateAsync(
                    setters => setters.SetProperty(notification => notification.IsRead, true),
                    cancellationToken) > 0;

            item = await VisibleNotifications(db, userId)
                .Where(notification => notification.Id == notificationId)
                .Select(notification => new NotificationDto(
                    notification.Id,
                    notification.Title,
                    notification.Content,
                    notification.IsRead,
                    notification.CreatedAt,
                    notification.Kind))
                .FirstOrDefaultAsync(cancellationToken);
        }

        if (changed)
            await broadcaster.NotifyAsync(userId, InvalidationTitle, cancellationToken);

        if (item is null)
            return ServiceResult<NotificationDto>.Fail(ServiceErrorType.NotFound, "Notification not found.");

        return ServiceResult<NotificationDto>.Ok(item);
    }

    public async Task<ServiceResult<int>> MarkAllReadAsync(
        string? userId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userId))
            return ServiceResult<int>.Fail(ServiceErrorType.Unauthorized, "Not signed in.");

        int updated;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            if (!await IsActiveUserAsync(db, userId, cancellationToken))
                return ServiceResult<int>.Fail(ServiceErrorType.Unauthorized, "Account is not active.");

            updated = await VisibleNotifications(db, userId)
                .Where(notification => !notification.IsRead)
                .ExecuteUpdateAsync(
                    setters => setters.SetProperty(notification => notification.IsRead, true),
                    cancellationToken);
        }

        if (updated > 0)
            await broadcaster.NotifyAsync(userId, InvalidationTitle, cancellationToken);

        return ServiceResult<int>.Ok(updated);
    }

    private static Task<bool> IsActiveUserAsync(
        ApplicationDbContext db,
        string userId,
        CancellationToken cancellationToken) =>
        db.Users
            .AsNoTracking()
            .AnyAsync(user => user.Id == userId && user.IsActive, cancellationToken);

    private static IQueryable<Notification> VisibleNotifications(ApplicationDbContext db, string userId) =>
        db.Notifications
            .AsNoTracking()
            .Where(notification => notification.UserId == userId
                && (notification.Kind == null || notification.Kind != NotificationKinds.JobAlert));
}
