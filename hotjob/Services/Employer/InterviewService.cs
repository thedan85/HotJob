using System.ComponentModel.DataAnnotations;
using hotjob.DTOs.Employer;
using hotjob.Models;
using hotjob.Models.Application;
using hotjob.Repositories.Employer;
using hotjob.Services.Common;
using hotjob.Services.Notifications;
using Microsoft.Extensions.Logging;

namespace hotjob.Services.Employer;

public sealed class InterviewService(
    IApplicantRepository repo,
    TimeProvider timeProvider,
    ILogger<InterviewService> logger,
    INotificationBroadcaster? broadcaster = null) : IInterviewService
{
    public async Task<ServiceResult<InterviewResponse>> CreateAsync(
        string? userId,
        int applicationId,
        CreateInterviewRequest request,
        CancellationToken cancellationToken = default)
    {
        var employerResult = await EmployerGuard.RequireActiveAsync(repo, userId, cancellationToken);
        if (!employerResult.Success)
            return ServiceResult<InterviewResponse>.Fail(employerResult.ErrorType!.Value, employerResult.Errors);

        var createErrors = ValidateRequest(request);
        if (createErrors.Count > 0)
            return ServiceResult<InterviewResponse>.Fail(ServiceErrorType.Validation, createErrors);
        if (request.InterviewDate.Kind == DateTimeKind.Unspecified)
            return ServiceResult<InterviewResponse>.Fail(ServiceErrorType.Validation, "Interview date and time must include a time zone (UTC). Example: 2026-10-05T09:00:00Z.");

        var now = timeProvider.GetUtcNow().UtcDateTime;
        if (VietnamTime.NormalizeToUtc(request.InterviewDate) <= now)
            return ServiceResult<InterviewResponse>.Fail(ServiceErrorType.Validation, "Interview date and time must be in the future.");
        if (!request.InterviewType.HasValue || !Enum.IsDefined(request.InterviewType.Value))
            return ServiceResult<InterviewResponse>.Fail(ServiceErrorType.Validation, "A valid interview type is required.");
        if (request.Round is < 1 or > 100)
            return ServiceResult<InterviewResponse>.Fail(ServiceErrorType.Validation, "Interview round must be between 1 and 100.");

        Interview? addedInterview = null;
        ApplicationStatusHistory? addedHistory = null;
        Notification? addedNotification = null;
        string? recipient = null;
        string? notificationTitle = null;
        var committed = false;
        ApplicationStatusSync? statusSync = null;

        // Read before the transaction (as in ApplicantService), then lock the
        // application row as the transaction's first statement: a withdrawal
        // or rejection committing between this read and the lock makes the
        // lock fail below, and a withdrawal/rejection starting after the lock
        // waits for this transaction, then runs after the interview exists
        // (both of those paths CAS the application row before touching
        // interviews, so they then see and cancel the new row). The status
        // itself is never changed by the lock step.
        var app = await repo.GetOwnedForUpdateAsync(
            employerResult.Data!.CompanyProfileId, applicationId, cancellationToken);
        if (app is null)
            return ServiceResult<InterviewResponse>.Fail(ServiceErrorType.NotFound, "Application not found.");
        if (app.CurrentStatus is ApplicationStatus.Offered or ApplicationStatus.Rejected or ApplicationStatus.Withdrawn)
            return ServiceResult<InterviewResponse>.Fail(
                ServiceErrorType.Conflict, $"Cannot schedule an interview for an application with status {app.CurrentStatus}.");
        if (!await repo.IsUserActiveAsync(app.Candidate.UserId, cancellationToken))
            return ServiceResult<InterviewResponse>.Fail(
                ServiceErrorType.Conflict, "Candidate account is unavailable.");

        var candidateUserId = app.Candidate.UserId;
        var jobTitle = app.JobPosting.Title;
        var expectedStatus = app.CurrentStatus;
        var expectedAppliedAt = app.AppliedAt;

        await using var tx = await repo.BeginTransactionAsync(cancellationToken);
        try
        {
            var locked = await repo.TryLockOwnedApplicationAsync(
                employerResult.Data!.CompanyProfileId, applicationId, expectedStatus, cancellationToken,
                expectedAppliedAt: expectedAppliedAt);
            if (!locked)
            {
                await tx.RollbackAsync(cancellationToken);
                return ServiceResult<InterviewResponse>.Fail(
                    ServiceErrorType.Conflict,
                    $"Application changed from {expectedStatus} before the interview was scheduled.");
            }

            // Recheck under the application lock, holding the user-row lock:
            // a deactivation landing after the pre-transaction check must
            // still lose, whichever side commits first.
            if (!await repo.IsUserActiveLockedAsync(candidateUserId, cancellationToken))
            {
                await tx.RollbackAsync(cancellationToken);
                return ServiceResult<InterviewResponse>.Fail(
                    ServiceErrorType.Conflict, "Candidate account is unavailable.");
            }

            // Duplicate round/time only counts current-cycle interviews:
            // prior-cycle rows (created before the latest resubmit marker)
            // must not block scheduling in the fresh cycle.
            var cycleStartInterviewId = await repo.GetCycleStartInterviewIdAsync(applicationId, cancellationToken);
            var existingInterviews = await repo.ListInterviewsAsync(applicationId, cancellationToken);
            var requestedDate = VietnamTime.NormalizeToUtc(request.InterviewDate);
            if (existingInterviews.Any(existing => ApplicantService.IsInCurrentCycle(cycleStartInterviewId, existing)
                && existing.Status != InterviewStatus.Cancelled
                && (existing.Round == request.Round || VietnamTime.NormalizeToUtc(existing.InterviewDate) == requestedDate)))
            {
                await tx.RollbackAsync(cancellationToken);
                return ServiceResult<InterviewResponse>.Fail(
                    ServiceErrorType.Conflict, "An interview with the same round or time already exists for this application.");
            }

            // Scheduling advances Pending/Viewed/Shortlisted to Interviewing in
            // this transaction; if that CAS loses, the scheduling fails too.
            if (app.CurrentStatus is ApplicationStatus.Pending or ApplicationStatus.Viewed or ApplicationStatus.Shortlisted)
            {
                var advanced = await repo.TryUpdateApplicationStatusAsync(
                    employerResult.Data!.CompanyProfileId, applicationId,
                    expectedStatus, ApplicationStatus.Interviewing, cancellationToken,
                    expectedAppliedAt: expectedAppliedAt);
                if (advanced.Affected == 0)
                {
                    await tx.RollbackAsync(cancellationToken);
                    return ServiceResult<InterviewResponse>.Fail(
                        ServiceErrorType.Conflict,
                        $"Application changed from {expectedStatus} before the interview was scheduled.");
                }

                // CAS succeeded: keep its tracked-status sync for rollback
                // restoration in the finally below (a later failure must not
                // leave the tracked application looking Interviewing while
                // the database rolled back to Shortlisted).
                statusSync = advanced.Sync;

                addedHistory = new ApplicationStatusHistory
                {
                    ApplicationId = app.Id,
                    Status = ApplicationStatus.Interviewing,
                    ChangedByUserId = userId,
                    Notes = "Interview scheduled.",
                    ChangedAt = now
                };
                repo.AddHistory(addedHistory);
            }

            addedInterview = new Interview
            {
                ApplicationId = app.Id,
                Round = request.Round,
                InterviewDate = VietnamTime.NormalizeToUtc(request.InterviewDate),
                LocationOrLink = string.IsNullOrWhiteSpace(request.LocationOrLink) ? null : request.LocationOrLink.Trim(),
                InterviewType = request.InterviewType,
                Notes = string.IsNullOrWhiteSpace(request.Notes) ? null : request.Notes.Trim(),
                InternalNotes = string.IsNullOrWhiteSpace(request.InternalNotes) ? null : request.InternalNotes.Trim(),
                Status = InterviewStatus.Scheduled,
                Revision = 0
            };
            repo.AddInterview(addedInterview);

            notificationTitle = NotificationText.Title("Interview scheduled");
            if (await repo.IsUserActiveAsync(candidateUserId, cancellationToken))
            {
                addedNotification = new Notification
                {
                    UserId = candidateUserId,
                    Title = notificationTitle,
                    Content = NotificationText.InterviewContent(
                        NotificationKinds.InterviewScheduled, jobTitle, addedInterview),
                    Kind = NotificationKinds.InterviewScheduled,
                    RelatedJobPostingId = app.JobPostingId,
                    IsRead = false,
                    CreatedAt = now
                };
                repo.AddNotification(addedNotification);
                recipient = candidateUserId;
            }

            await repo.SaveChangesAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);
            committed = true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await tx.RollbackAsync(cancellationToken);
            logger.LogError(ex, "Create interview for application {ApplicationId} failed.", applicationId);
            throw;
        }
        finally
        {
            // Conflict, save/commit failure and cancellation all land here.
            // Only this call's instances are detached; unrelated tracked work is untouched.
            // A successful Shortlisted CAS sync is also rolled back in the
            // tracker so a same-context retry does not see a phantom
            // Interviewing status while the database is still Shortlisted.
            if (!committed)
            {
                if (addedInterview is not null)
                    repo.DetachInterview(addedInterview);
                if (addedHistory is not null)
                    repo.DetachHistory(addedHistory);
                if (addedNotification is not null)
                    repo.DetachNotification(addedNotification);
                if (statusSync is not null)
                    await repo.RestoreApplicationStatusSyncAsync(statusSync, CancellationToken.None);
            }
        }

        // Persistence is confirmed; a canceled realtime push must not undo the write.
        if (recipient is not null && broadcaster is not null)
            await broadcaster.NotifyAsync(recipient, notificationTitle!, cancellationToken);

        return ServiceResult<InterviewResponse>.Ok(ApplicantMapping.ToInterviewResponse(addedInterview!));
    }

    public async Task<ServiceResult<IReadOnlyList<InterviewResponse>>> ListAsync(
        string? userId,
        int applicationId,
        CancellationToken cancellationToken = default)
    {
        var employerResult = await EmployerGuard.RequireActiveAsync(repo, userId, cancellationToken);
        if (!employerResult.Success)
            return ServiceResult<IReadOnlyList<InterviewResponse>>.Fail(employerResult.ErrorType!.Value, employerResult.Errors);

        if (!await repo.IsApplicationOwnedAsync(employerResult.Data!.CompanyProfileId, applicationId, cancellationToken))
            return ServiceResult<IReadOnlyList<InterviewResponse>>.Fail(ServiceErrorType.NotFound, "Application not found.");

        var interviews = await repo.ListInterviewsAsync(applicationId, cancellationToken);
        return ServiceResult<IReadOnlyList<InterviewResponse>>.Ok(
            interviews.Select(ApplicantMapping.ToInterviewResponse).ToArray());
    }

    public async Task<ServiceResult<InterviewResponse>> UpdateAsync(
        string? userId,
        int interviewId,
        UpdateInterviewRequest request,
        CancellationToken cancellationToken = default)
    {
        var employerResult = await EmployerGuard.RequireActiveAsync(repo, userId, cancellationToken);
        if (!employerResult.Success)
            return ServiceResult<InterviewResponse>.Fail(employerResult.ErrorType!.Value, employerResult.Errors);

        var updateErrors = ValidateRequest(request);
        if (updateErrors.Count > 0)
            return ServiceResult<InterviewResponse>.Fail(ServiceErrorType.Validation, updateErrors);
        if (request.InterviewDate is { Kind: DateTimeKind.Unspecified })
            return ServiceResult<InterviewResponse>.Fail(ServiceErrorType.Validation, "Interview date and time must include a time zone (UTC). Example: 2026-10-05T09:00:00Z.");

        var now = timeProvider.GetUtcNow().UtcDateTime;
        if (request.InterviewType.HasValue && !Enum.IsDefined(request.InterviewType.Value))
            return ServiceResult<InterviewResponse>.Fail(ServiceErrorType.Validation, "Invalid interview type.");
        if (request.Status.HasValue && !Enum.IsDefined(request.Status.Value))
            return ServiceResult<InterviewResponse>.Fail(ServiceErrorType.Validation, "Invalid interview status.");
        if (request.InterviewDate.HasValue && VietnamTime.NormalizeToUtc(request.InterviewDate.Value) <= now)
            return ServiceResult<InterviewResponse>.Fail(ServiceErrorType.Validation, "Interview date and time must be in the future.");
        if (request.Round is < 1 or > 100)
            return ServiceResult<InterviewResponse>.Fail(ServiceErrorType.Validation, "Interview round must be between 1 and 100.");

        var interview = await repo.GetOwnedInterviewForUpdateAsync(
            employerResult.Data!.CompanyProfileId, interviewId, cancellationToken);
        if (interview is null)
            return ServiceResult<InterviewResponse>.Fail(ServiceErrorType.NotFound, "Interview not found.");

        // Same terminal guard as CreateAsync: a withdrawn/rejected (or offered)
        // application must not have its interviews rescheduled or completed,
        // even when an orphaned Scheduled row predates the status change.
        // CancelAsync stays available: cancelling is cleanup, not a reschedule.
        if (interview.Application.CurrentStatus is ApplicationStatus.Offered
            or ApplicationStatus.Rejected or ApplicationStatus.Withdrawn)
            return ServiceResult<InterviewResponse>.Fail(
                ServiceErrorType.Conflict,
                $"Cannot update an interview for an application with status {interview.Application.CurrentStatus}.");

        // Terminal interviews never move again: Completed cannot be cancelled retroactively, Cancelled cannot be resurrected.
        if (request.Status.HasValue && request.Status.Value != interview.Status
            && !(interview.Status == InterviewStatus.Scheduled && request.Status.Value is InterviewStatus.Completed or InterviewStatus.Cancelled))
            return ServiceResult<InterviewResponse>.Fail(
                ServiceErrorType.Conflict, $"Cannot change an interview from {interview.Status} to {request.Status.Value}.");

        var replacement = Snapshot(interview);
        if (request.Round.HasValue)
            replacement.Round = request.Round.Value;
        if (request.InterviewDate.HasValue)
            replacement.InterviewDate = VietnamTime.NormalizeToUtc(request.InterviewDate.Value);
        if (request.LocationOrLink is not null)
            replacement.LocationOrLink = Normalize(request.LocationOrLink);
        if (request.InterviewType.HasValue)
            replacement.InterviewType = request.InterviewType;
        if (request.Notes is not null)
            replacement.Notes = Normalize(request.Notes);
        if (request.InternalNotes is not null)
            replacement.InternalNotes = Normalize(request.InternalNotes);
        if (request.Status.HasValue)
            replacement.Status = request.Status.Value;

        // Terminal interviews are frozen in every field (round, date/time,
        // location, type, notes and internal notes alike).
        if (interview.Status is InterviewStatus.Completed or InterviewStatus.Cancelled
            && !SameVisibleValues(interview, replacement))
            return ServiceResult<InterviewResponse>.Fail(
                ServiceErrorType.Validation,
                $"A {interview.Status} interview can no longer be edited.");

        // An identical repeat is a silent no-op, even for a locked candidate.
        if (SameVisibleValues(interview, replacement))
            return ServiceResult<InterviewResponse>.Ok(ApplicantMapping.ToInterviewResponse(interview));

        // Locked candidates cannot be rescheduled/completed. The only
        // exemption is a cancel that changes nothing but the status itself;
        // bundled field edits riding along with a cancel still lose
        // (CancelAsync, which only flips the status, also stays open).
        var isCancelOnly = replacement.Status == InterviewStatus.Cancelled
            && replacement.Round == interview.Round
            && replacement.InterviewDate == interview.InterviewDate
            && replacement.LocationOrLink == interview.LocationOrLink
            && replacement.InterviewType == interview.InterviewType
            && replacement.Notes == interview.Notes
            && replacement.InternalNotes == interview.InternalNotes;
        if (!isCancelOnly
            && !await repo.IsUserActiveAsync(interview.Application.Candidate.UserId, cancellationToken))
            return ServiceResult<InterviewResponse>.Fail(
                ServiceErrorType.Conflict, "Candidate account is unavailable.");

        // Reschedule/complete/edit: the guarded write also requires the
        // application to still be open in the database at write time, and
        // the locked-candidate recheck re-runs under that lock in Persist.
        return await PersistAsync(employerResult.Data!.CompanyProfileId, interview, replacement, requireOpenApplication: true, requireActiveCandidate: !isCancelOnly, cancellationToken);
    }

    public async Task<ServiceResult<InterviewResponse>> CancelAsync(
        string? userId,
        int interviewId,
        CancellationToken cancellationToken = default)
    {
        var employerResult = await EmployerGuard.RequireActiveAsync(repo, userId, cancellationToken);
        if (!employerResult.Success)
            return ServiceResult<InterviewResponse>.Fail(employerResult.ErrorType!.Value, employerResult.Errors);

        var interview = await repo.GetOwnedInterviewForUpdateAsync(
            employerResult.Data!.CompanyProfileId, interviewId, cancellationToken);
        if (interview is null)
            return ServiceResult<InterviewResponse>.Fail(ServiceErrorType.NotFound, "Interview not found.");

        if (interview.Status == InterviewStatus.Completed)
            return ServiceResult<InterviewResponse>.Fail(
                ServiceErrorType.Conflict, "A completed interview cannot be cancelled.");

        var replacement = Snapshot(interview);
        replacement.Status = InterviewStatus.Cancelled;
        if (SameVisibleValues(interview, replacement))
            return ServiceResult<InterviewResponse>.Ok(ApplicantMapping.ToInterviewResponse(interview));

        // Cancellation is cleanup, not a reschedule: it stays available even
        // for a Scheduled row orphaned on a terminal application.
        return await PersistAsync(employerResult.Data!.CompanyProfileId, interview, replacement, requireOpenApplication: false, requireActiveCandidate: false, cancellationToken);
    }

    /// <summary>One guarded write, history-free notification and post-commit push.</summary>
    private async Task<ServiceResult<InterviewResponse>> PersistAsync(
        int companyProfileId,
        Interview current,
        Interview replacement,
        bool requireOpenApplication,
        bool requireActiveCandidate,
        CancellationToken cancellationToken)
    {
        var candidateUserId = current.Application.Candidate.UserId;
        var jobTitle = current.Application.JobPosting.Title;
        // Only entering Cancelled is a cancellation; edits while already cancelled are updates.
        var isCancel = current.Status != InterviewStatus.Cancelled
            && replacement.Status == InterviewStatus.Cancelled;
        var kind = isCancel ? NotificationKinds.InterviewCancelled : NotificationKinds.InterviewUpdated;
        var title = NotificationText.Title(isCancel ? "Interview cancelled" : "Interview updated");
        var now = timeProvider.GetUtcNow().UtcDateTime;
        Notification? addedNotification = null;
        string? recipient = null;
        var committed = false;

        await using var tx = await repo.BeginTransactionAsync(cancellationToken);
        try
        {
            // Lock the application row first (as CreateAsync does) so the duplicate
            // check below is atomic against concurrent creates/updates: writers
            // serialize on this lock, then read each other's committed interviews.
            var locked = await repo.TryLockOwnedApplicationAsync(
                companyProfileId, current.ApplicationId, current.Application.CurrentStatus, cancellationToken,
                expectedAppliedAt: current.Application.AppliedAt);
            if (!locked)
            {
                await tx.RollbackAsync(cancellationToken);
                return ServiceResult<InterviewResponse>.Fail(
                    ServiceErrorType.Conflict,
                    $"Application changed from {current.Application.CurrentStatus} before the update.");
            }

            // Recheck under the application lock: a deactivation landing
            // after the caller's pre-transaction check must still lose.
            // Pure cancellations pass requireActiveCandidate: false.
            if (requireActiveCandidate
                && !await repo.IsUserActiveLockedAsync(candidateUserId, cancellationToken))
            {
                await tx.RollbackAsync(cancellationToken);
                return ServiceResult<InterviewResponse>.Fail(
                    ServiceErrorType.Conflict, "Candidate account is unavailable.");
            }

            if (replacement.Status != InterviewStatus.Cancelled)
            {
                var cycleStartInterviewId = await repo.GetCycleStartInterviewIdAsync(current.ApplicationId, cancellationToken);
                var existingInterviews = await repo.ListInterviewsAsync(current.ApplicationId, cancellationToken);
                if (existingInterviews.Any(existing => existing.Id != current.Id
                    && ApplicantService.IsInCurrentCycle(cycleStartInterviewId, existing)
                    && existing.Status != InterviewStatus.Cancelled
                    && (existing.Round == replacement.Round || VietnamTime.NormalizeToUtc(existing.InterviewDate) == replacement.InterviewDate)))
                {
                    await tx.RollbackAsync(cancellationToken);
                    return ServiceResult<InterviewResponse>.Fail(
                        ServiceErrorType.Conflict, "An interview with the same round or time already exists for this application.");
                }
            }

            var affected = await repo.TryUpdateInterviewAsync(
                companyProfileId, current.Id, current.Revision, replacement, requireOpenApplication, cancellationToken);
            if (affected == 0)
            {
                await tx.RollbackAsync(cancellationToken);
                return ServiceResult<InterviewResponse>.Fail(
                    ServiceErrorType.Conflict,
                    $"Interview changed from revision {current.Revision} before the update.");
            }

            // Generated messages go only to a still-active candidate account.
            if (await repo.IsUserActiveAsync(candidateUserId, cancellationToken))
            {
                addedNotification = new Notification
                {
                    UserId = candidateUserId,
                    Title = title,
                    Content = NotificationText.InterviewContent(kind, jobTitle, replacement),
                    Kind = kind,
                    RelatedJobPostingId = current.Application.JobPostingId,
                    IsRead = false,
                    CreatedAt = now
                };
                repo.AddNotification(addedNotification);
                recipient = candidateUserId;
            }

            await repo.SaveChangesAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);
            committed = true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await tx.RollbackAsync(cancellationToken);
            logger.LogError(ex, "Update interview {InterviewId} failed.", current.Id);
            throw;
        }
        finally
        {
            if (!committed && addedNotification is not null)
                repo.DetachNotification(addedNotification);
        }

        if (recipient is not null && broadcaster is not null)
            await broadcaster.NotifyAsync(recipient, title, cancellationToken);

        return ServiceResult<InterviewResponse>.Ok(ApplicantMapping.ToInterviewResponse(replacement));
    }

    private static List<string> ValidateRequest(object? request)
    {
        if (request is null)
            return ["Interview data is required."];

        var results = new List<ValidationResult>();
        Validator.TryValidateObject(request, new ValidationContext(request), results, validateAllProperties: true);
        return results.Select(result => result.ErrorMessage).OfType<string>().ToList();
    }

    /// <summary>Detached replacement: the guarded write never trusts tracked state or request keys.</summary>
    private static Interview Snapshot(Interview interview) => new()
    {
        Id = interview.Id,
        ApplicationId = interview.ApplicationId,
        Round = interview.Round,
        InterviewDate = interview.InterviewDate,
        LocationOrLink = interview.LocationOrLink,
        InterviewType = interview.InterviewType,
        Notes = interview.Notes,
        InternalNotes = interview.InternalNotes,
        Status = interview.Status,
        Revision = interview.Revision
    };

    private static string? Normalize(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static bool SameVisibleValues(Interview current, Interview candidate) =>
        current.Round == candidate.Round
        && current.InterviewDate == candidate.InterviewDate
        && current.LocationOrLink == candidate.LocationOrLink
        && current.InterviewType == candidate.InterviewType
        && current.Notes == candidate.Notes
        && current.InternalNotes == candidate.InternalNotes
        && current.Status == candidate.Status;
}
