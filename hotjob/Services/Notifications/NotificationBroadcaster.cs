namespace hotjob.Services.Notifications;

/// <summary>Bridges saved notifications to active circuits without failing the write.</summary>
public sealed class NotificationBroadcaster(
    INotificationRealtime realtime,
    ILogger<NotificationBroadcaster> logger) : INotificationBroadcaster
{
    public async Task NotifyAsync(
        string userId,
        string title,
        CancellationToken cancellationToken = default)
    {
        try
        {
            // Title is legacy signature only; never log user-authored content.
            logger.LogDebug("Invalidating notification inbox for user {UserId}.", userId);
            await realtime.PublishAsync(userId, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // Transport cancellation after commit is best-effort, not a failed write.
            logger.LogDebug("Notification invalidation for user {UserId} was canceled.", userId);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Notification push to user {UserId} failed.", userId);
        }
    }
}
