using System.ComponentModel.DataAnnotations;
using hotjob.DTOs.Employer;
using hotjob.Models;
using hotjob.Models.Application;
using hotjob.Repositories.Employer;
using hotjob.Services.Common;
using hotjob.Services.ML;
using hotjob.Services.Notifications;
using Microsoft.Extensions.Logging;

namespace hotjob.Services.Employer;

public sealed class ApplicantService(
    IApplicantRepository repo,
    ILogger<ApplicantService> logger,
    TimeProvider timeProvider,
    INotificationBroadcaster? broadcaster = null,
    // Optional only so existing direct constructions (tests) keep compiling;
    // DI registers IMatchScoreService, and ListAsync uses it whenever a
    // match-filtered/sorted list needs rows that are not stored yet.
    IMatchScoreService? matchScoreService = null) : IApplicantService
{
    private readonly TimeProvider clock = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));

    public async Task<ServiceResult<PagedResult<ApplicantListItemResponse>>> ListAsync(
        string? userId,
        ApplicantListQuery query,
        CancellationToken cancellationToken = default)
    {
        var employerResult = await EmployerGuard.RequireActiveAsync(repo, userId, cancellationToken);
        if (!employerResult.Success)
            return ServiceResult<PagedResult<ApplicantListItemResponse>>.Fail(employerResult.ErrorType!.Value, employerResult.Errors);

        query.Page = Math.Max(query.Page, 1);
        query.PageSize = Math.Clamp(query.PageSize, 1, 100);

        if (query.MinMatch is < 0 or > 100)
            return ServiceResult<PagedResult<ApplicantListItemResponse>>.Fail(
                ServiceErrorType.Validation, "Minimum match must be between 0 and 100.");

        // Match filtering/sorting reads persisted coverage rows only, so score
        // every matching applicant who lacks a current row first — otherwise
        // applying never wrote a row and the applicant vanished under
        // MinMatch (or sank to the end under sort=match) regardless of real
        // coverage. This runs before paging, so TotalCount stays accurate.
        var needsMatchScores = query.MinMatch is > 0
            || string.Equals(query.Sort, "match", StringComparison.OrdinalIgnoreCase);
        if (needsMatchScores && matchScoreService is not null)
        {
            await EnsureMatchScoresAsync(
                employerResult.Data!.CompanyProfileId, query, cancellationToken);
        }

        var (items, total) = await repo.ListOwnedAsync(
            employerResult.Data!.CompanyProfileId,
            query.JobPostingId, query.Status,
            string.IsNullOrWhiteSpace(query.Search) ? null : query.Search.Trim(),
            query.Page, query.PageSize,
            query.Sort,
            query.MinMatch,
            cancellationToken);

        var matchScores = await repo.ListMatchScoresAsync(
            items.Select(application => (application.JobPostingId, application.ResumeId)).ToList(),
            cancellationToken);

        return ServiceResult<PagedResult<ApplicantListItemResponse>>.Ok(new PagedResult<ApplicantListItemResponse>
        {
            // A missing (or legacy-marked, hence filtered) row must stay "no score",
            // not silently become 0%. GetValueOrDefault would return default(double)=0.
            Items = items.Select(application => ApplicantMapping.ToListItem(
                    application,
                    matchScores.TryGetValue((application.JobPostingId, application.ResumeId), out var score)
                        ? score
                        : null))
                .ToArray(),
            Page = query.Page,
            PageSize = query.PageSize,
            TotalCount = total,
            TotalPages = (int)Math.Ceiling(total / (double)query.PageSize)
        });
    }

    /// <summary>
    /// Ensures a current coverage row for every owned application matching the
    /// list's non-match filters. Rows already carrying the coverage marker are
    /// trusted as-is (the same cache candidate lists reuse); missing or
    /// legacy-marked rows are recomputed through <see cref="IMatchScoreService"/>
    /// so the weighted-coverage formula lives in exactly one place.
    /// A job with no required skills cannot be scored (<c>Available == false</c>,
    /// no row persisted): such applicants stay score-less instead of becoming
    /// 0%. They therefore cannot meet a positive MinMatch, sink to the end of
    /// a match sort, and surface with a null percentage when no filter is set.
    /// </summary>
    private async Task EnsureMatchScoresAsync(
        int companyProfileId,
        ApplicantListQuery query,
        CancellationToken cancellationToken)
    {
        var candidates = await repo.ListMatchScoringCandidatesAsync(
            companyProfileId,
            query.JobPostingId, query.Status,
            string.IsNullOrWhiteSpace(query.Search) ? null : query.Search.Trim(),
            cancellationToken);
        if (candidates.Count == 0)
            return;

        var stored = await repo.ListMatchScoresAsync(
            candidates.Select(candidate => (candidate.JobPostingId, candidate.ResumeId)).Distinct().ToList(),
            cancellationToken);

        foreach (var candidate in candidates.DistinctBy(
                     candidate => (candidate.CandidateId, candidate.JobPostingId, candidate.ResumeId)))
        {
            if (stored.ContainsKey((candidate.JobPostingId, candidate.ResumeId)))
                continue;

            var scored = await matchScoreService!.EnsureCoverageAsync(
                candidate.CandidateId, candidate.JobPostingId, candidate.ResumeId, cancellationToken);
            if (!scored.Success)
            {
                // Not silently dropped by us — the SQL filter/sort still sees
                // no row — but leave a trace: the applicant stays visible
                // unscored outside a positive MinMatch instead of failing
                // the whole list over one broken application.
                logger.LogWarning(
                    "Could not score applicant candidate {CandidateId} for job {JobPostingId} resume {ResumeId}: {Errors}",
                    candidate.CandidateId, candidate.JobPostingId, candidate.ResumeId,
                    string.Join("; ", scored.Errors));
            }
            // Available=false (job lists no required skills) is the documented
            // unscorable case above, not a failure: no row, no invented 0%.
        }
    }

    public async Task<ServiceResult<ApplicantDetailResponse>> GetDetailAsync(
        string? userId,
        int applicationId,
        CancellationToken cancellationToken = default)
    {
        var employerResult = await EmployerGuard.RequireActiveAsync(repo, userId, cancellationToken);
        if (!employerResult.Success)
            return ServiceResult<ApplicantDetailResponse>.Fail(employerResult.ErrorType!.Value, employerResult.Errors);

        var app = await repo.GetOwnedDetailAsync(employerResult.Data!.CompanyProfileId, applicationId, cancellationToken);
        if (app is null)
            return ServiceResult<ApplicantDetailResponse>.Fail(ServiceErrorType.NotFound, "Application not found.");

        return ServiceResult<ApplicantDetailResponse>.Ok(ApplicantMapping.ToDetail(app));
    }

    public async Task<ServiceResult<ApplicantDetailResponse>> UpdateStatusAsync(
        string? userId,
        int applicationId,
        UpdateStatusRequest request,
        CancellationToken cancellationToken = default)
    {
        var validationResults = new List<ValidationResult>();
        if (!Validator.TryValidateObject(request, new ValidationContext(request), validationResults, validateAllProperties: true))
            return ServiceResult<ApplicantDetailResponse>.Fail(ServiceErrorType.Validation, validationResults.Select(result => result.ErrorMessage ?? "Invalid value."));

        var notes = request.Notes?.Trim();
        var internalNotes = request.InternalNotes?.Trim();
        var target = request.Status;

        if (!Enum.IsDefined(target))
            return ServiceResult<ApplicantDetailResponse>.Fail(ServiceErrorType.Validation, "Invalid status value.");
        if (target == ApplicationStatus.Withdrawn)
            return ServiceResult<ApplicantDetailResponse>.Fail(
                ServiceErrorType.Validation, "Employers cannot mark an application as Withdrawn.");

        var employerResult = await EmployerGuard.RequireActiveAsync(repo, userId, cancellationToken);
        if (!employerResult.Success)
            return ServiceResult<ApplicantDetailResponse>.Fail(employerResult.ErrorType!.Value, employerResult.Errors);

        var app = await repo.GetOwnedForUpdateAsync(
            employerResult.Data!.CompanyProfileId, applicationId, cancellationToken);
        if (app is null)
            return ServiceResult<ApplicantDetailResponse>.Fail(ServiceErrorType.NotFound, "Application not found.");

        if (!IsTransitionAllowed(app.CurrentStatus, target))
            return ServiceResult<ApplicantDetailResponse>.Fail(
                ServiceErrorType.Conflict,
                $"Cannot change status from {app.CurrentStatus} to {target}.");

        if (app.CurrentStatus == target)
            return await GetDetailAsync(userId, applicationId, cancellationToken);

        // Locked candidates cannot be advanced (same wording as manual
        // messaging). Rejecting is interview-cancellation cleanup, so it
        // stays available for a locked account.
        if (target != ApplicationStatus.Rejected
            && app.Candidate?.UserId is { } lockedCandidateId
            && !await repo.IsUserActiveAsync(lockedCandidateId, cancellationToken))
            return ServiceResult<ApplicantDetailResponse>.Fail(
                ServiceErrorType.Conflict, "Candidate account is unavailable.");

        // An offer needs a completed interview when interviews exist at all
        // (cancelled rows and prior-cycle rows do not count); with none, the
        // offer is allowed. Re-run under the CAS lock below as well.
        if (target == ApplicationStatus.Offered
            && OfferInterviewGateBlocked(
                await repo.ListInterviewsAsync(applicationId, cancellationToken),
                await repo.GetCycleStartInterviewIdAsync(applicationId, cancellationToken)))
            return ServiceResult<ApplicantDetailResponse>.Fail(
                ServiceErrorType.Conflict,
                "Complete at least one interview before making an offer.");

        var expectedStatus = app.CurrentStatus;
        var expectedAppliedAt = app.AppliedAt;
        var candidateUserId = app.Candidate.UserId;
        var title = NotificationText.Title($"Application {target}");
        var content = NotificationText.Content(string.IsNullOrWhiteSpace(notes)
            ? $"Your application for \"{app.JobPosting.Title}\" is now {target}."
            : $"Your application for \"{app.JobPosting.Title}\" is now {target}. {notes}");
        var now = clock.GetUtcNow().UtcDateTime;
        string? recipient = null;
        ApplicationStatusHistory? addedHistory = null;
        Notification? addedNotification = null;
        var committed = false;
        ApplicationStatusSync? statusSync = null;
        IReadOnlyList<InterviewCancellationSync> interviewSyncs = [];

        await using var tx = await repo.BeginTransactionAsync(cancellationToken);
        try
        {
            var casResult = await repo.TryUpdateApplicationStatusAsync(
                employerResult.Data!.CompanyProfileId, applicationId, expectedStatus, target, cancellationToken,
                expectedAppliedAt: expectedAppliedAt);
            if (casResult.Affected == 0)
            {
                await tx.RollbackAsync(cancellationToken);
                return ServiceResult<ApplicantDetailResponse>.Fail(
                    ServiceErrorType.Conflict,
                    $"Application changed from {expectedStatus} before the status update.");
            }

            // The CAS succeeded: remember the tracked status sync so a later
            // rollback below can restore the exact pre-CAS tracking state
            // (a lost CAS syncs to the winner's committed value, which a
            // rollback here must not undo, so it is never restored).
            statusSync = casResult.Sync;

            // Recheck under the CAS lock: a deactivation landing after the
            // pre-transaction check must still lose (Rejected cleanup exempt).
            if (target != ApplicationStatus.Rejected
                && !await repo.IsUserActiveLockedAsync(candidateUserId, cancellationToken))
            {
                await tx.RollbackAsync(cancellationToken);
                return ServiceResult<ApplicantDetailResponse>.Fail(
                    ServiceErrorType.Conflict, "Candidate account is unavailable.");
            }

            // Re-run the offer gate under the lock so an interview completed
            // or scheduled after the pre-transaction read is the one judged.
            if (target == ApplicationStatus.Offered
                && OfferInterviewGateBlocked(
                    await repo.ListInterviewsAsync(applicationId, cancellationToken),
                    await repo.GetCycleStartInterviewIdAsync(applicationId, cancellationToken)))
            {
                await tx.RollbackAsync(cancellationToken);
                return ServiceResult<ApplicantDetailResponse>.Fail(
                    ServiceErrorType.Conflict,
                    "Complete at least one interview before making an offer.");
            }

            // Individual rejection cancels this application's Scheduled interviews
            // (Revision++ each, Completed/Cancelled untouched) in this same
            // transaction, so status, history, notification and cancellations
            // commit — or roll back — together. The revision bump makes an
            // employer edit started from the pre-rejection revision lose its
            // guarded interview update.
            if (target is ApplicationStatus.Rejected or ApplicationStatus.Offered)
                interviewSyncs = await repo.CancelScheduledInterviewsAsync(applicationId, cancellationToken);

            addedHistory = new ApplicationStatusHistory
            {
                ApplicationId = app.Id,
                Status = target,
                ChangedByUserId = userId,
                Notes = string.IsNullOrWhiteSpace(notes) ? null : notes,
                InternalNotes = string.IsNullOrWhiteSpace(internalNotes) ? null : internalNotes,
                ChangedAt = now
            };
            repo.AddHistory(addedHistory);

            // Generated messages go only to a still-active candidate account.
            if (await repo.IsUserActiveAsync(candidateUserId, cancellationToken))
            {
                addedNotification = new Notification
                {
                    UserId = candidateUserId,
                    Title = title,
                    Content = content,
                    Kind = NotificationKinds.ApplicationStatusChanged,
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
            logger.LogError(ex, "Update application {ApplicationId} status failed.", applicationId);
            throw;
        }
        finally
        {
            // Covers Conflict, save/commit failures and cancellation. Only this
            // call's instances are detached; unrelated tracked work is untouched.
            // The CAS/bulk-cancel property syncs are also rolled back in the
            // tracker (other pending edits on those rows preserved), so the
            // same-context state matches the rolled-back database — otherwise
            // a retry would see the application as already at the target
            // status and silently no-op while the database is still open.
            if (!committed)
            {
                if (addedHistory is not null)
                    repo.DetachHistory(addedHistory);
                if (addedNotification is not null)
                    repo.DetachNotification(addedNotification);
                if (statusSync is not null)
                    await repo.RestoreApplicationStatusSyncAsync(statusSync, CancellationToken.None);
                if (interviewSyncs.Count > 0)
                    await repo.RestoreInterviewCancellationSyncsAsync(interviewSyncs, CancellationToken.None);
            }
        }

        // Persistence is confirmed; a canceled realtime push must not undo the write.
        if (recipient is not null && broadcaster is not null)
            await broadcaster.NotifyAsync(recipient, title, cancellationToken);

        return await GetDetailAsync(userId, applicationId, cancellationToken);
    }

    /// <summary>
    /// Current-cycle scope for interviews, by creation order: the marker is
    /// the latest "Application resubmitted" history row Id (0 when never
    /// revived). Interviews created after it belong to the fresh cycle;
    /// prior-cycle interviews never count, whatever their scheduled dates
    /// (a future-dated interview completed early in a prior cycle must not
    /// satisfy the new cycle's offer gate or block its rounds).
    /// </summary>
    internal static bool IsInCurrentCycle(int cycleStartInterviewId, Interview interview) =>
        interview.Id > cycleStartInterviewId;

    private static bool OfferInterviewGateBlocked(IReadOnlyList<Interview> interviews, int cycleStartInterviewId)
    {
        var currentCycle = interviews.Where(interview => IsInCurrentCycle(cycleStartInterviewId, interview)).ToList();
        return currentCycle.Any(interview => interview.Status != InterviewStatus.Cancelled)
            && !currentCycle.Any(interview => interview.Status == InterviewStatus.Completed);
    }

    /// <summary>Forward-only: Pending→Viewed→Shortlisted→Interviewing→Offered; Rejected reachable from any open state and retracts an Offered offer. Rejected/Withdrawn are terminal.</summary>
    internal static bool IsTransitionAllowed(ApplicationStatus current, ApplicationStatus target)
    {
        if (current == target)
            return true;
        if (current is ApplicationStatus.Rejected or ApplicationStatus.Withdrawn)
            return false;
        if (target == ApplicationStatus.Rejected)
            return current is ApplicationStatus.Pending or ApplicationStatus.Viewed
                or ApplicationStatus.Shortlisted or ApplicationStatus.Interviewing
                or ApplicationStatus.Offered;
        return (current, target) switch
        {
            (ApplicationStatus.Pending, ApplicationStatus.Viewed) => true,
            (ApplicationStatus.Viewed, ApplicationStatus.Shortlisted) => true,
            (ApplicationStatus.Shortlisted, ApplicationStatus.Interviewing) => true,
            (ApplicationStatus.Interviewing, ApplicationStatus.Offered) => true,
            _ => false
        };
    }
}
