using hotjob.DTOs.Job;
using hotjob.DTOs.Notifications;
using hotjob.Services.Common;
using hotjob.Services.Notifications;

namespace hotjob.Tests.Support;

/// <summary>
/// Test-only inbox controls for list/count failures and delayed operations.
/// Every operation still delegates to the real SQLite-backed service by default.
/// </summary>
internal sealed class ScriptedInbox(INotificationInboxService inner) : INotificationInboxService
{
    public bool FailList { get; set; }
    public bool FailCount { get; set; }
    public int? CountOverride { get; set; }
    public bool FailMarkRead { get; set; }
    public bool FailSecondMarkRead { get; set; }
    public bool FailMarkAllRead { get; set; }
    public bool HoldList { get; set; }
    public bool HoldMarkRead { get; set; }
    public bool HoldSecondMarkRead { get; set; }
    public bool HoldMarkAllRead { get; set; }
    public TaskCompletionSource? ListStarted { get; set; }
    public TaskCompletionSource? ListGate { get; set; }
    public TaskCompletionSource? MarkReadStarted { get; set; }
    public TaskCompletionSource? MarkReadGate { get; set; }
    public TaskCompletionSource? SecondMarkReadStarted { get; set; }
    public TaskCompletionSource? SecondMarkReadGate { get; set; }
    public TaskCompletionSource? MarkAllReadStarted { get; set; }
    public TaskCompletionSource? MarkAllReadGate { get; set; }

    public async Task<ServiceResult<PagedResponse<NotificationDto>>> ListAsync(
        string? userId, int page, int pageSize, CancellationToken cancellationToken = default)
    {
        if (HoldList)
        {
            ListStarted?.TrySetResult();
            if (ListGate is not null) await ListGate.Task.WaitAsync(cancellationToken);
        }

        return FailList
            ? ServiceResult<PagedResponse<NotificationDto>>.Fail(
                ServiceErrorType.Validation, "Database unavailable.")
            : await inner.ListAsync(userId, page, pageSize, cancellationToken);
    }

    public Task<ServiceResult<int>> UnreadCountAsync(
        string? userId, CancellationToken cancellationToken = default) =>
        FailCount
            ? Task.FromResult(ServiceResult<int>.Fail(
                ServiceErrorType.Validation, "Count unavailable."))
            : CountOverride is { } count
                ? Task.FromResult(ServiceResult<int>.Ok(count))
                : inner.UnreadCountAsync(userId, cancellationToken);

    public async Task<ServiceResult<NotificationDto>> MarkReadAsync(
        string? userId, int notificationId, CancellationToken cancellationToken = default)
    {
        // Capture this call's gate and outcome policy before awaiting: later calls may change the flags.
        var holdSecond = HoldSecondMarkRead;
        var fail = holdSecond ? FailSecondMarkRead : FailMarkRead;
        if (holdSecond)
        {
            SecondMarkReadStarted?.TrySetResult();
            if (SecondMarkReadGate is not null) await SecondMarkReadGate.Task.WaitAsync(cancellationToken);
        }
        else if (HoldMarkRead)
        {
            MarkReadStarted?.TrySetResult();
            if (MarkReadGate is not null) await MarkReadGate.Task.WaitAsync(cancellationToken);
        }

        return fail
            ? ServiceResult<NotificationDto>.Fail(ServiceErrorType.Validation, "Read failed.")
            : await inner.MarkReadAsync(userId, notificationId, cancellationToken);
    }

    public async Task<ServiceResult<int>> MarkAllReadAsync(
        string? userId, CancellationToken cancellationToken = default)
    {
        if (HoldMarkAllRead)
        {
            MarkAllReadStarted?.TrySetResult();
            if (MarkAllReadGate is not null) await MarkAllReadGate.Task.WaitAsync(cancellationToken);
        }

        return FailMarkAllRead
            ? ServiceResult<int>.Fail(ServiceErrorType.Validation, "Mark all failed.")
            : await inner.MarkAllReadAsync(userId, cancellationToken);
    }
}
