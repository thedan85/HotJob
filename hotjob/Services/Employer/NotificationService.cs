using hotjob.DTOs.Employer;
using hotjob.Models;
using hotjob.Repositories.Employer;
using hotjob.Services.Common;
using hotjob.Services.Notifications;

namespace hotjob.Services.Employer;

public sealed class NotificationService(
    IApplicantRepository repo,
    TimeProvider timeProvider,
    INotificationBroadcaster? broadcaster = null) : INotificationService
{
    public async Task<ServiceResult<NotificationResponse>> NotifyAsync(
        string? userId,
        int applicationId,
        SendNotificationRequest request,
        CancellationToken cancellationToken = default)
    {
        var title = request.Title?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(title))
            return ServiceResult<NotificationResponse>.Fail(ServiceErrorType.Validation, "Title is required.");
        if (title.Length > 200)
            return ServiceResult<NotificationResponse>.Fail(
                ServiceErrorType.Validation, "Title must be at most 200 characters.");

        var content = string.IsNullOrWhiteSpace(request.Content) ? null : request.Content.Trim();
        if (content?.Length > 2000)
            return ServiceResult<NotificationResponse>.Fail(
                ServiceErrorType.Validation, "Content must be at most 2000 characters.");

        var employerResult = await EmployerGuard.RequireActiveAsync(repo, userId, cancellationToken);
        if (!employerResult.Success)
            return ServiceResult<NotificationResponse>.Fail(employerResult.ErrorType!.Value, employerResult.Errors);

        var app = await repo.GetOwnedForUpdateAsync(
            employerResult.Data!.CompanyProfileId, applicationId, cancellationToken);
        if (app is null)
            return ServiceResult<NotificationResponse>.Fail(ServiceErrorType.NotFound, "Application not found.");
        if (!await repo.IsUserActiveAsync(app.Candidate.UserId, cancellationToken))
            return ServiceResult<NotificationResponse>.Fail(
                ServiceErrorType.Conflict, "Candidate account is unavailable.");

        var notification = new Notification
        {
            UserId = app.Candidate.UserId,
            // Free-form messages: Kind stays null (the model convention for them), so the
            // (UserId, Kind, job) unique index never blocks a second message; the job id
            // link is what lets the admin dispute view find the message again.
            RelatedJobPostingId = app.JobPostingId,
            Title = title,
            Content = content,
            IsRead = false,
            CreatedAt = timeProvider.GetUtcNow().UtcDateTime
        };
        repo.AddNotification(notification);
        await repo.SaveChangesAsync(cancellationToken);

        // Persistence is confirmed; a canceled realtime push must not look like a failed send.
        if (broadcaster is not null)
            await broadcaster.NotifyAsync(notification.UserId, title, cancellationToken);

        return ServiceResult<NotificationResponse>.Ok(ApplicantMapping.ToNotificationResponse(notification));
    }
}
