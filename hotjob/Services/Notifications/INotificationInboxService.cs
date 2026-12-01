using hotjob.DTOs.Job;
using hotjob.DTOs.Notifications;
using hotjob.Services.Common;

namespace hotjob.Services.Notifications;

/// <summary>User-owned inbox reads and read actions for any active signed-in account.</summary>
public interface INotificationInboxService
{
    Task<ServiceResult<PagedResponse<NotificationDto>>> ListAsync(
        string? userId,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default);

    Task<ServiceResult<int>> UnreadCountAsync(
        string? userId,
        CancellationToken cancellationToken = default);

    Task<ServiceResult<NotificationDto>> MarkReadAsync(
        string? userId,
        int notificationId,
        CancellationToken cancellationToken = default);

    Task<ServiceResult<int>> MarkAllReadAsync(
        string? userId,
        CancellationToken cancellationToken = default);
}
