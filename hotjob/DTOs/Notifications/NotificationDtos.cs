namespace hotjob.DTOs.Notifications;

/// <summary>A notification in the signed-in user's shared inbox.</summary>
public sealed record NotificationDto(
    int Id,
    string Title,
    string? Content,
    bool IsRead,
    DateTime CreatedAt,
    string? Kind);
