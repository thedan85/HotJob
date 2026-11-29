using hotjob.DTOs.Candidate;
using hotjob.DTOs.Job;
using hotjob.DTOs.Notifications;
using hotjob.Services.Common;
using hotjob.Services.Notifications;

namespace hotjob.Services.Candidate;

/// <summary>
/// Routes notification reads/writes through the per-circuit <see cref="CircuitDbGate"/>
/// so they never overlap another component's query on the shared scoped DbContext.
/// </summary>
public sealed class NotificationFeed(INotificationInboxService inner, CircuitDbGate gate)
{
    public async Task<ServiceResult<PagedResponse<MyNotificationDto>>> ListAsync(
        string? userId, int page, int pageSize, CancellationToken cancellationToken = default)
    {
        var result = await gate.RunAsync(
            () => inner.ListAsync(userId, page, pageSize, cancellationToken));
        if (!result.Success)
            return ServiceResult<PagedResponse<MyNotificationDto>>.Fail(
                result.ErrorType!.Value, result.Errors);

        var data = result.Data!;
        return ServiceResult<PagedResponse<MyNotificationDto>>.Ok(new PagedResponse<MyNotificationDto>
        {
            Items = data.Items.Select(ToDto).ToArray(),
            TotalCount = data.TotalCount,
            Page = data.Page,
            PageSize = data.PageSize
        });
    }

    public Task<ServiceResult<int>> UnreadCountAsync(
        string? userId, CancellationToken cancellationToken = default) =>
        gate.RunAsync(() => inner.UnreadCountAsync(userId, cancellationToken));

    public async Task<ServiceResult<MyNotificationDto>> MarkReadAsync(
        string? userId, int notificationId, CancellationToken cancellationToken = default)
    {
        var result = await gate.RunAsync(
            () => inner.MarkReadAsync(userId, notificationId, cancellationToken));
        return result.Success
            ? ServiceResult<MyNotificationDto>.Ok(ToDto(result.Data!))
            : ServiceResult<MyNotificationDto>.Fail(result.ErrorType!.Value, result.Errors);
    }

    public Task<ServiceResult<int>> MarkAllReadAsync(
        string? userId, CancellationToken cancellationToken = default) =>
        gate.RunAsync(() => inner.MarkAllReadAsync(userId, cancellationToken));

    private static MyNotificationDto ToDto(NotificationDto notification) =>
        new(notification.Id, notification.Title, notification.Content, notification.IsRead, notification.CreatedAt);
}
