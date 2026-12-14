using System.Data;
using System.Data.Common;
using System.ComponentModel.DataAnnotations;
using hotjob.Data;
using hotjob.DTOs.Job;
using hotjob.Models;
using hotjob.Models.Application;
using hotjob.Models.Job;
using hotjob.Models.ML;
using hotjob.Models.Users;
using hotjob.Repositories.Job;
using hotjob.Services.Billing;
using hotjob.Services.Common;
using hotjob.Services.JobAlerts;
using hotjob.Services.ML;
using hotjob.Services.Notifications;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MySqlConnector;

namespace hotjob.Services.Job;

public sealed class JobService(
    ApplicationDbContext dbContext,
    IJobPostingRepository jobRepository,
    IEntitlementService entitlementService,
    IJobAlertService jobAlertService,
    ILogger<JobService> logger,
    TimeProvider timeProvider,
    INotificationBroadcaster? broadcaster = null,
    IServiceScopeFactory? scopeFactory = null,
    IMatchScoreService? matchScoreService = null) : IJobService
{
    private readonly TimeProvider clock = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));

    public async Task<ServiceResult<JobDetailResponse>> CreateAsync(
        string userId,
        CreateJobRequest request,
        CancellationToken cancellationToken = default)
    {
        var employer = await GetAuthorizedEmployerAsync(userId, cancellationToken);
        if (employer is null)
        {
            return ServiceResult<JobDetailResponse>.Fail(ServiceErrorType.Unauthorized, "Employer membership is not active or the company is not approved.");
        }

        if (request is null)
        {
            return ServiceResult<JobDetailResponse>.Fail(ServiceErrorType.Validation, "Job data is required.");
        }

        Normalize(request);
        var errors = await ValidateAsync(request, cancellationToken);
        if (errors.Count > 0)
        {
            return ServiceResult<JobDetailResponse>.Fail(ServiceErrorType.Validation, errors);
        }

        var entitlement = await entitlementService.GetForCompanyAsync(
            employer.CompanyProfileId, employer.IsOwner, cancellationToken);
        if (entitlement is null)
        {
            return ServiceResult<JobDetailResponse>.Fail(
                ServiceErrorType.Unauthorized, "Employer membership is not active or the company is not approved.");
        }

        if (!entitlement.CanAddJob)
        {
            return ServiceResult<JobDetailResponse>.Fail(
                ServiceErrorType.Conflict, JobSlotLimitMessage(entitlement));
        }

        var requestedStatus = request.Status ?? JobStatus.Draft;

        // Automatically convert Published to PendingApproval when creating
        var actualStatus = requestedStatus == JobStatus.Published ? JobStatus.PendingApproval : requestedStatus;

        var job = new JobPosting
        {
            CompanyProfileId = employer.CompanyProfileId,
            CreatedByEmployerId = employer.Id,
            Title = request.Title.Trim(),
            Description = request.Description.Trim(),
            SalaryMin = request.SalaryMin,
            SalaryMax = request.SalaryMax,
            ExperienceRequired = request.ExperienceRequired,
            JobType = request.JobType,
            ExpiryDate = request.ExpiryDate,
            Status = actualStatus,
            SubmittedForApprovalAt = actualStatus == JobStatus.PendingApproval ? clock.GetUtcNow().UtcDateTime : null,
            JobSkills = request.Skills
                .Select(skill => new JobSkill
                {
                    SkillId = skill.SkillId,
                    ImportanceWeight = skill.ImportanceWeight,
                    MinYears = skill.MinYears
                })
                .ToList(),
            CategoryMappings = request.CategoryIds
                .Select(categoryId => new JobCategoryMapping { JobCategoryId = categoryId })
                .ToList()
        };

        ServiceResult<JobDetailResponse> detail;
        try
        {
            await using var tx = await dbContext.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
            // Re-read inside the transaction so parallel creates cannot both pass on a stale count.
            var currentEntitlement = await entitlementService.GetForCompanyAsync(
                employer.CompanyProfileId, employer.IsOwner, cancellationToken);
            if (currentEntitlement is null)
            {
                await tx.RollbackAsync(cancellationToken);
                return ServiceResult<JobDetailResponse>.Fail(
                    ServiceErrorType.Conflict, JobSlotLimitMessage(entitlement));
            }
            if (!currentEntitlement.CanAddJob)
            {
                await tx.RollbackAsync(cancellationToken);
                return ServiceResult<JobDetailResponse>.Fail(
                    ServiceErrorType.Conflict, JobSlotLimitMessage(currentEntitlement));
            }

            entitlement = currentEntitlement;
            await jobRepository.AddAsync(job, cancellationToken);
            await jobRepository.SaveChangesAsync(cancellationToken);
            detail = await GetDetailAsync(employer.CompanyProfileId, job.Id, cancellationToken);
            if (!detail.Success)
            {
                await tx.RollbackAsync(cancellationToken);
                DetachJobGraph(job);
                return detail;
            }

            await tx.CommitAsync(cancellationToken);
        }
        catch (Exception ex) when (IsQuotaRace(ex))
        {
            logger.LogWarning(ex, "Job quota race while creating a job for company {CompanyId}; returning the quota conflict.", employer.CompanyProfileId);
            DetachJobGraph(job);
            return ServiceResult<JobDetailResponse>.Fail(
                ServiceErrorType.Conflict, JobSlotLimitMessage(entitlement));
        }
        catch (Exception)
        {
            DetachJobGraph(job);
            throw;
        }

        logger.LogInformation("Employer {EmployerId} created job {JobId} with status {Status}.", employer.Id, job.Id, actualStatus);
        if (job.Status == JobStatus.Published)
        {
            await TryNotifyPublishedAsync(job.Id, cancellationToken);
        }

        return detail;
    }

    public async Task<ServiceResult<JobDetailResponse>> UpdateAsync(
        string userId,
        int id,
        UpdateJobRequest request,
        CancellationToken cancellationToken = default)
    {
        var employer = await GetAuthorizedEmployerAsync(userId, cancellationToken);
        if (employer is null)
        {
            return ServiceResult<JobDetailResponse>.Fail(ServiceErrorType.Unauthorized, "Employer membership is not active or the company is not approved.");
        }

        if (request is null)
        {
            return ServiceResult<JobDetailResponse>.Fail(ServiceErrorType.Validation, "Job data is required.");
        }

        Normalize(request);
        var errors = await ValidateAsync(request, cancellationToken);
        if (errors.Count > 0)
        {
            return ServiceResult<JobDetailResponse>.Fail(ServiceErrorType.Validation, errors);
        }

        var job = await jobRepository.GetByIdOwnedAsync(id, employer.CompanyProfileId, includeDetails: false, cancellationToken);
        if (job is null)
        {
            return ServiceResult<JobDetailResponse>.Fail(ServiceErrorType.NotFound, "Job not found.");
        }

        var wasPublished = job.Status == JobStatus.Published;
        var requestedStatus = request.Status ?? job.Status;

        // Draft is the one status DeleteOrCloseAsync hard-deletes, so a job candidates have applied to
        // must never return to it: the Application FK cascades and would erase every applicant.
        if (requestedStatus == JobStatus.Draft
            && job.Status != JobStatus.Draft
            && await dbContext.Applications.AnyAsync(application => application.JobPostingId == job.Id, cancellationToken))
        {
            return ServiceResult<JobDetailResponse>.Fail(
                ServiceErrorType.Conflict,
                "This job already has applications, so it cannot go back to Draft. Publish or close it instead.");
        }

        // Closed/Expired/Rejected jobs hold no quota slot; moving one back into the pipeline takes one.
        var reopening = job.Status is JobStatus.Closed or JobStatus.Expired or JobStatus.Rejected
            && requestedStatus is JobStatus.Draft or JobStatus.Published;
        if (reopening && job.ModeratedAt is not null)
        {
            return ServiceResult<JobDetailResponse>.Fail(
                ServiceErrorType.Conflict,
                "This job was removed by an administrator and cannot be reopened.");
        }

        // Save, match-score invalidation and the detail read share one transaction: a failure
        // after the save must not leave the new skills live with stale scores.
        EmployerEntitlement? reopenEntitlement = null;
        ServiceResult<JobDetailResponse> detail;
        try
        {
            await using var tx = await dbContext.Database.BeginTransactionAsync(
                reopening ? IsolationLevel.Serializable : IsolationLevel.ReadCommitted, cancellationToken);

            if (reopening)
            {
                reopenEntitlement = await entitlementService.GetForCompanyAsync(
                    employer.CompanyProfileId, employer.IsOwner, cancellationToken);
                if (reopenEntitlement is null)
                {
                    await tx.RollbackAsync(cancellationToken);
                    return ServiceResult<JobDetailResponse>.Fail(
                        ServiceErrorType.Unauthorized, "Employer membership is not active or the company is not approved.");
                }

                if (!reopenEntitlement.CanAddJob)
                {
                    await tx.RollbackAsync(cancellationToken);
                    return ServiceResult<JobDetailResponse>.Fail(
                        ServiceErrorType.Conflict, JobSlotLimitMessage(reopenEntitlement));
                }
            }

            // Only an admin-approved (or already live) job can go Published. Asking to publish anything
            // else - a Draft, a Rejected job, or reopening a Closed/Expired one - submits it for (re)review,
            // mirroring CreateAsync.
            var submittingForApproval = requestedStatus == JobStatus.Published
                && job.Status is not (JobStatus.Approved or JobStatus.Published);
            // The approval covers the text, pay and job type the admin read. Changing them on an approved or live job
            // sends it back for review (hidden until approved again) so a vetted posting cannot be swapped
            // for different content; skills, categories and the deadline come from fixed inputs and do not.
            var editedAfterReview = job.Status is JobStatus.Approved or JobStatus.Published
                && requestedStatus is JobStatus.Approved or JobStatus.Published
                && ReviewedContentChanged(job, request);
            if (submittingForApproval || editedAfterReview)
            {
                requestedStatus = JobStatus.PendingApproval;
                job.SubmittedForApprovalAt = clock.GetUtcNow().UtcDateTime;
                job.ReviewedAt = null;
                job.ReviewedByAdminId = null;
                job.RejectionReason = null;
            }

            job.Title = request.Title.Trim();
            job.Description = request.Description.Trim();
            job.SalaryMin = request.SalaryMin;
            job.SalaryMax = request.SalaryMax;
            var experienceChanged = job.ExperienceRequired != request.ExperienceRequired;
            job.ExperienceRequired = request.ExperienceRequired;
            job.JobType = request.JobType;
            job.ExpiryDate = request.ExpiryDate;
            job.Status = requestedStatus;

            var skillsChanged = ReplaceSkills(job, request.Skills);
            ReplaceCategories(job, request.CategoryIds);

            await jobRepository.SaveChangesAsync(cancellationToken);
            if (skillsChanged || experienceChanged)
            {
                await InvalidateMatchScoresAsync(job.Id, cancellationToken);
            }

            detail = await GetDetailAsync(employer.CompanyProfileId, job.Id, cancellationToken);
            if (!detail.Success)
            {
                await tx.RollbackAsync(cancellationToken);
                DetachJobGraph(job);
                return detail;
            }

            await tx.CommitAsync(cancellationToken);
        }
        catch (Exception ex) when (reopening && IsQuotaRace(ex))
        {
            logger.LogWarning(ex, "Job quota race while reopening job {JobId} for company {CompanyId}; returning the quota conflict.", job.Id, employer.CompanyProfileId);
            DetachJobGraph(job);
            return ServiceResult<JobDetailResponse>.Fail(
                ServiceErrorType.Conflict,
                reopenEntitlement is null
                    ? "You have used all your job slots on your plan. Upgrade to post more."
                    : JobSlotLimitMessage(reopenEntitlement));
        }
        catch (Exception)
        {
            DetachJobGraph(job);
            throw;
        }

        logger.LogInformation("Employer {EmployerId} updated job {JobId}.", employer.Id, job.Id);
        if (!wasPublished && job.Status == JobStatus.Published)
        {
            await TryNotifyPublishedAsync(job.Id, cancellationToken);
        }

        return detail;
    }

    public async Task<ServiceResult<JobDeleteResponse>> DeleteOrCloseAsync(
        string userId,
        int id,
        CancellationToken cancellationToken = default)
    {
        var employer = await GetAuthorizedEmployerAsync(userId, cancellationToken);
        if (employer is null)
        {
            return ServiceResult<JobDeleteResponse>.Fail(ServiceErrorType.Unauthorized, "Employer membership is not active or the company is not approved.");
        }

        var job = await dbContext.JobPostings
            .Include(posting => posting.Applications)
            .ThenInclude(application => application.Candidate)
            .FirstOrDefaultAsync(posting => posting.Id == id && posting.CompanyProfileId == employer.CompanyProfileId, cancellationToken);
        if (job is null)
        {
            return ServiceResult<JobDeleteResponse>.Fail(ServiceErrorType.NotFound, "Job not found.");
        }

        // Only a draft nobody applied to is deleted. Applications cascade with the job, so a draft that
        // still has applicants (e.g. from before drafts with applications were blocked) is closed instead,
        // keeping their applications, history and interviews.
        if (job.Status == JobStatus.Draft && job.Applications.Count == 0)
        {
            // Keep the previous delete graph: load applications before removal.
            await dbContext.JobPostings
                .Include(posting => posting.Applications).ThenInclude(application => application.Candidate)
                .FirstOrDefaultAsync(
                    posting => posting.Id == id && posting.CompanyProfileId == employer.CompanyProfileId,
                    cancellationToken);
            dbContext.JobPostings.Remove(job);
            try
            {
                await dbContext.SaveChangesAsync(cancellationToken);
            }
            catch (Exception)
            {
                // A failed delete would otherwise stay pending and retry on the next circuit save.
                // Detach the whole graph: Remove(job) also marked tracked skills/mappings Deleted.
                DetachJobGraph(job);
                throw;
            }
            logger.LogInformation("Employer {EmployerId} deleted draft job {JobId}.", employer.Id, job.Id);
            return ServiceResult<JobDeleteResponse>.Ok(new JobDeleteResponse(id, Closed: false, JobStatus.Draft));
        }

        var originalStatus = job.Status;
        var companyProfileId = job.CompanyProfileId;
        var changedAt = clock.GetUtcNow().UtcDateTime;
        // Read statuses fresh: the identity map may still hold a pre-status-change
        // application from an earlier ATS operation on this same context.
        var openApplications = await dbContext.Applications
            .AsNoTracking()
            .Where(application => application.JobPostingId == id
                && (application.CurrentStatus == ApplicationStatus.Pending
                    || application.CurrentStatus == ApplicationStatus.Viewed
                    || application.CurrentStatus == ApplicationStatus.Shortlisted
                    || application.CurrentStatus == ApplicationStatus.Interviewing))
            .Select(application => new
            {
                application.Id,
                Status = application.CurrentStatus,
                CandidateUserId = application.Candidate.UserId
            })
            .ToListAsync(cancellationToken);
        var notifiedUserIds = new List<string>();
        var addedHistories = new List<ApplicationStatusHistory>();
        var addedNotifications = new List<Notification>();
        var cancelledInterviews = new List<Interview>();
        // Rollback restorations for Modified tracked rows whose status
        // property was synced to a successful CAS result: if this close
        // later rolls back, the database returns to the pre-CAS value, so the
        // tracked entries must be restored to their exact pre-sync state
        // (other pending edits preserved). Lost-CAS syncs (to a winner's
        // committed value) are never captured — a rollback here cannot undo
        // the winner, so those tracked values are already correct.
        var statusRestores = new List<Action>();
        var committed = false;

        await using var tx = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            var jobAffected = await dbContext.JobPostings
                .Where(posting => posting.Id == id
                    && posting.CompanyProfileId == companyProfileId
                    && posting.Status == originalStatus)
                .ExecuteUpdateAsync(
                    setters => setters.SetProperty(posting => posting.Status, JobStatus.Closed),
                    cancellationToken);
            // Detach on a lost CAS too: a retry must re-read the winning status.
            // Snapshot unrelated pending rows first: detaching the job (loaded
            // with its applications) can cascade-detach pending dependents of
            // those applications, which must survive untouched. A Modified
            // tracked job keeps its pending edits instead: only its Status
            // property is synced to the database value (the CAS result or a
            // re-read winner value), so nothing stale can replay.
            var jobEntry = dbContext.Entry(job);
            if (jobEntry.State == EntityState.Unchanged)
            {
                var pendingBeforeJobDetach = dbContext.ChangeTracker.Entries()
                    .Where(entry => entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted
                        && !ReferenceEquals(entry.Entity, job))
                    .Select(entry => (entry.Entity, entry.State))
                    .ToList();
                jobEntry.State = EntityState.Detached;
                foreach (var (entity, state) in pendingBeforeJobDetach)
                    if (dbContext.Entry(entity).State == EntityState.Detached)
                        dbContext.Entry(entity).State = state;
            }
            else if (jobEntry.State == EntityState.Modified)
            {
                var databaseJobStatus = jobAffected == 1
                    ? JobStatus.Closed
                    : await dbContext.JobPostings.AsNoTracking()
                        .Where(posting => posting.Id == id)
                        .Select(posting => (JobStatus?)posting.Status)
                        .FirstOrDefaultAsync(cancellationToken);
                if (databaseJobStatus is null)
                {
                    jobEntry.State = EntityState.Detached;
                }
                else
                {
                    var statusProperty = jobEntry.Property(posting => posting.Status);
                    if (jobAffected == 1)
                    {
                        var capturedOriginal = (JobStatus)statusProperty.OriginalValue!;
                        var capturedCurrent = (JobStatus)statusProperty.CurrentValue!;
                        statusRestores.Add(() =>
                        {
                            if (jobEntry.State == EntityState.Detached)
                                return;
                            var capturedProperty = jobEntry.Property(posting => posting.Status);
                            capturedProperty.OriginalValue = capturedOriginal;
                            capturedProperty.CurrentValue = capturedCurrent;
                        });
                    }

                    statusProperty.OriginalValue = databaseJobStatus.Value;
                    statusProperty.CurrentValue = databaseJobStatus.Value;
                }
            }
            if (jobAffected == 0)
            {
                await tx.RollbackAsync(cancellationToken);
                return ConflictClose("Job");
            }

            foreach (var application in openApplications)
            {
                var affected = await dbContext.Applications
                    .Where(row => row.Id == application.Id
                        && row.JobPostingId == id
                        && row.CurrentStatus == application.Status)
                    .ExecuteUpdateAsync(
                        setters => setters.SetProperty(row => row.CurrentStatus, ApplicationStatus.Rejected),
                        cancellationToken);
                await DetachTrackedApplication(application.Id, affected == 1);
                if (affected == 0)
                {
                    await tx.RollbackAsync(cancellationToken);
                    return ConflictClose($"Application {application.Id}");
                }

                var scheduledInterviews = await dbContext.Interviews
                    .Where(interview => interview.ApplicationId == application.Id
                        && interview.Status == InterviewStatus.Scheduled)
                    .ToListAsync(cancellationToken);
                foreach (var interview in scheduledInterviews)
                {
                    interview.Status = InterviewStatus.Cancelled;
                    // Automatic cancellation advances the revision so an employer
                    // edit begun at the pre-close revision loses its guarded update.
                    interview.Revision++;
                    cancelledInterviews.Add(interview);
                }

                var history = new ApplicationStatusHistory
                {
                    ApplicationId = application.Id,
                    Status = ApplicationStatus.Rejected,
                    ChangedByUserId = userId,
                    Notes = ApplicationHistoryNotes.JobClosed,
                    ChangedAt = changedAt
                };
                dbContext.ApplicationStatusHistories.Add(history);
                addedHistories.Add(history);

                if (await dbContext.Users.AsNoTracking().AnyAsync(
                        user => user.Id == application.CandidateUserId && user.IsActive, cancellationToken))
                {
                    var notification = new Notification
                    {
                        UserId = application.CandidateUserId,
                        Title = NotificationText.Title("Application closed"),
                        Content = NotificationText.Content(scheduledInterviews.Count > 0
                            ? $"The job \"{job.Title}\" is no longer open, so your application was closed and your scheduled interview was cancelled. Reason: Job closed."
                            : $"The job \"{job.Title}\" is no longer open, so your application was closed. Reason: Job closed."),
                        Kind = NotificationKinds.ApplicationStatusChanged,
                        RelatedJobPostingId = job.Id,
                        IsRead = false,
                        CreatedAt = changedAt
                    };
                    dbContext.Notifications.Add(notification);
                    addedNotifications.Add(notification);
                    notifiedUserIds.Add(application.CandidateUserId);
                }
            }

            await dbContext.SaveChangesAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);
            committed = true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await tx.RollbackAsync(cancellationToken);
            logger.LogError(ex, "Closing job {JobId} failed.", id);
            throw;
        }
        finally
        {
            // Conflict paths, save/commit failures and cancellation all land here.
            if (!committed)
                DetachPendingWrites();
        }

        // Commit is confirmed; a failed realtime push must not report a failed close.
        if (broadcaster is not null)
        {
            foreach (var userIdToNotify in notifiedUserIds.Distinct(StringComparer.Ordinal))
                await broadcaster.NotifyAsync(userIdToNotify, "Application closed", cancellationToken);
        }

        logger.LogInformation("Employer {EmployerId} closed job {JobId}.", employer.Id, job.Id);
        return ServiceResult<JobDeleteResponse>.Ok(new JobDeleteResponse(id, Closed: true, JobStatus.Closed));

        static ServiceResult<JobDeleteResponse> ConflictClose(string what) =>
            ServiceResult<JobDeleteResponse>.Fail(ServiceErrorType.Conflict, $"{what} changed during close.");

        async Task DetachTrackedApplication(int applicationId, bool casSucceeded)
        {
            var tracked = dbContext.ChangeTracker.Entries<Application>()
                .FirstOrDefault(entry => entry.Entity.Id == applicationId);
            if (tracked is null)
                return;

            if (tracked.State == EntityState.Modified)
            {
                // Keep the tracked row (and its pending non-status edits);
                // sync only CurrentStatus to the database value (this CAS's
                // Rejected, or a winner's status re-read here) so a later
                // SaveChanges cannot replay the stale expected status.
                var databaseStatus = await dbContext.Applications.AsNoTracking()
                    .Where(row => row.Id == applicationId)
                    .Select(row => (ApplicationStatus?)row.CurrentStatus)
                    .FirstOrDefaultAsync(cancellationToken);
                if (databaseStatus is null)
                {
                    tracked.State = EntityState.Detached;
                    return;
                }

                var statusProperty = tracked.Property(application => application.CurrentStatus);
                if (casSucceeded)
                {
                    var capturedOriginal = (ApplicationStatus)statusProperty.OriginalValue!;
                    var capturedCurrent = (ApplicationStatus)statusProperty.CurrentValue!;
                    statusRestores.Add(() =>
                    {
                        if (tracked.State == EntityState.Detached)
                            return;
                        var capturedProperty = tracked.Property(application => application.CurrentStatus);
                        capturedProperty.OriginalValue = capturedOriginal;
                        capturedProperty.CurrentValue = capturedCurrent;
                    });
                }

                statusProperty.OriginalValue = databaseStatus.Value;
                statusProperty.CurrentValue = databaseStatus.Value;
                return;
            }

            if (tracked.State != EntityState.Unchanged)
                return;

            // Detaching a principal can cascade-detach pending dependents in
            // this shared context. Snapshot them first (excluding the
            // application itself) and put back any that the detach drops;
            // never silently discard unrelated pending work.
            var pendingBeforeDetach = dbContext.ChangeTracker.Entries()
                .Where(entry => entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted
                    && !ReferenceEquals(entry.Entity, tracked.Entity))
                .Select(entry => (entry.Entity, entry.State))
                .ToList();

            tracked.State = EntityState.Detached;

            foreach (var (entity, state) in pendingBeforeDetach)
                if (dbContext.Entry(entity).State == EntityState.Detached)
                    dbContext.Entry(entity).State = state;
        }

        // Detach only this call's Added instances; unrelated pending rows in
        // the shared scoped context must survive a failed close. For the
        // interviews this call cancelled, revert only this call's
        // Status/Revision edits (their in-memory Cancelled/Revision++ was
        // rolled back, so a retry re-reads the persisted Scheduled rows via
        // the identity map) while preserving any other pending edits on them.
        void DetachPendingWrites()
        {
            // Roll back the tracked status syncs of successful CASs (the
            // database rolled back to the pre-CAS values); pending edits on
            // those rows beyond the status property are preserved.
            foreach (var restore in statusRestores)
                restore();
            foreach (var history in addedHistories)
                dbContext.Entry(history).State = EntityState.Detached;
            foreach (var notification in addedNotifications)
                dbContext.Entry(notification).State = EntityState.Detached;
            foreach (var interview in cancelledInterviews)
            {
                var interviewEntry = dbContext.Entry(interview);
                if (interviewEntry.State == EntityState.Detached)
                    continue;
                interviewEntry.Property(row => row.Status).CurrentValue =
                    interviewEntry.Property(row => row.Status).OriginalValue;
                interviewEntry.Property(row => row.Revision).CurrentValue =
                    interviewEntry.Property(row => row.Revision).OriginalValue;
            }
        }
    }

    public async Task<ServiceResult<JobDetailResponse>> AssignCategoriesAsync(
        string userId,
        int id,
        AssignCategoriesRequest request,
        CancellationToken cancellationToken = default)
    {
        var employer = await GetAuthorizedEmployerAsync(userId, cancellationToken);
        if (employer is null)
        {
            return ServiceResult<JobDetailResponse>.Fail(ServiceErrorType.Unauthorized, "Employer membership is not active or the company is not approved.");
        }

        var categoryIds = (request?.CategoryIds ?? new List<int>()).Distinct().ToList();
        if (categoryIds.Count > 100)
            return ServiceResult<JobDetailResponse>.Fail(ServiceErrorType.Validation, "At most 100 categories are allowed.");
        var errors = await MissingCategoriesAsync(categoryIds, cancellationToken);
        if (errors.Count > 0)
        {
            return ServiceResult<JobDetailResponse>.Fail(ServiceErrorType.Validation, errors);
        }

        var job = await jobRepository.GetByIdOwnedAsync(id, employer.CompanyProfileId, includeDetails: false, cancellationToken);
        if (job is null)
        {
            return ServiceResult<JobDetailResponse>.Fail(ServiceErrorType.NotFound, "Job not found.");
        }
        if (job.Status is JobStatus.Closed or JobStatus.Rejected or JobStatus.Expired)
        {
            return ServiceResult<JobDetailResponse>.Fail(ServiceErrorType.Validation, $"Categories cannot be changed on a {job.Status} job.");
        }

        await using var tx = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            // Lock the job row and recheck inside the transaction: a close/reject/expiry that
            // landed after the pre-transaction load must not let this edit through.
            await JobClosure.LockJobRowAsync(dbContext, job.Id, job.ExpiryDate, cancellationToken);
            var currentStatus = await ReloadJobStatusAsync(job.Id, job.CompanyProfileId, cancellationToken);
            if (currentStatus is null)
            {
                await tx.RollbackAsync(cancellationToken);
                DetachJobGraph(job);
                return ServiceResult<JobDetailResponse>.Fail(ServiceErrorType.NotFound, "Job not found.");
            }
            if (currentStatus is JobStatus.Closed or JobStatus.Rejected or JobStatus.Expired)
            {
                await tx.RollbackAsync(cancellationToken);
                DetachJobGraph(job);
                return ServiceResult<JobDetailResponse>.Fail(ServiceErrorType.Validation, $"Categories cannot be changed on a {currentStatus} job.");
            }

            ReplaceCategories(job, categoryIds);
            await jobRepository.SaveChangesAsync(cancellationToken);

            var detail = await GetDetailAsync(employer.CompanyProfileId, job.Id, cancellationToken);
            if (!detail.Success)
            {
                await tx.RollbackAsync(cancellationToken);
                DetachJobGraph(job);
                return detail;
            }

            await tx.CommitAsync(cancellationToken);
            return detail;
        }
        catch (Exception)
        {
            DetachJobGraph(job);
            throw;
        }
    }

    public async Task<ServiceResult<JobDetailResponse>> AssignSkillsAsync(
        string userId,
        int id,
        AssignSkillsRequest request,
        CancellationToken cancellationToken = default)
    {
        var employer = await GetAuthorizedEmployerAsync(userId, cancellationToken);
        if (employer is null)
        {
            return ServiceResult<JobDetailResponse>.Fail(ServiceErrorType.Unauthorized, "Employer membership is not active or the company is not approved.");
        }

        var skills = DistinctSkills(request?.Skills ?? new List<JobSkillInput>());
        if (skills.Count > 100)
            return ServiceResult<JobDetailResponse>.Fail(ServiceErrorType.Validation, "At most 100 skills are allowed.");
        var errors = ValidateSkillRequirements(skills);
        errors.AddRange(await MissingSkillsAsync(skills.Select(skill => skill.SkillId).ToList(), cancellationToken));
        if (errors.Count > 0)
        {
            return ServiceResult<JobDetailResponse>.Fail(ServiceErrorType.Validation, errors);
        }

        var job = await jobRepository.GetByIdOwnedAsync(id, employer.CompanyProfileId, includeDetails: false, cancellationToken);
        if (job is null)
        {
            return ServiceResult<JobDetailResponse>.Fail(ServiceErrorType.NotFound, "Job not found.");
        }
        if (job.Status is JobStatus.Closed or JobStatus.Rejected or JobStatus.Expired)
        {
            return ServiceResult<JobDetailResponse>.Fail(ServiceErrorType.Validation, $"Skills cannot be changed on a {job.Status} job.");
        }

        // Skills, score invalidation and the detail read commit together or not at all.
        await using var tx = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            // Lock the job row and recheck inside the transaction (see AssignCategoriesAsync).
            await JobClosure.LockJobRowAsync(dbContext, job.Id, job.ExpiryDate, cancellationToken);
            var currentStatus = await ReloadJobStatusAsync(job.Id, job.CompanyProfileId, cancellationToken);
            if (currentStatus is null)
            {
                await tx.RollbackAsync(cancellationToken);
                DetachJobGraph(job);
                return ServiceResult<JobDetailResponse>.Fail(ServiceErrorType.NotFound, "Job not found.");
            }
            if (currentStatus is JobStatus.Closed or JobStatus.Rejected or JobStatus.Expired)
            {
                await tx.RollbackAsync(cancellationToken);
                DetachJobGraph(job);
                return ServiceResult<JobDetailResponse>.Fail(ServiceErrorType.Validation, $"Skills cannot be changed on a {currentStatus} job.");
            }

            var skillsChanged = ReplaceSkills(job, skills);
            await jobRepository.SaveChangesAsync(cancellationToken);
            if (skillsChanged)
            {
                await InvalidateMatchScoresAsync(job.Id, cancellationToken);
            }

            var detail = await GetDetailAsync(employer.CompanyProfileId, job.Id, cancellationToken);
            if (!detail.Success)
            {
                await tx.RollbackAsync(cancellationToken);
                DetachJobGraph(job);
                return detail;
            }

            await tx.CommitAsync(cancellationToken);
            return detail;
        }
        catch (Exception)
        {
            DetachJobGraph(job);
            throw;
        }
    }

    public async Task<ServiceResult<IReadOnlyDictionary<JobStatus, int>>> GetStatusCountsAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        var employer = await GetAuthorizedEmployerAsync(userId, cancellationToken);
        if (employer is null)
        {
            return ServiceResult<IReadOnlyDictionary<JobStatus, int>>.Fail(ServiceErrorType.Unauthorized, "Employer membership is not active or the company is not approved.");
        }

        // One GROUP BY instead of one COUNT round-trip per status.
        var rows = await dbContext.JobPostings
            .AsNoTracking()
            .Where(job => job.CompanyProfileId == employer.CompanyProfileId)
            .GroupBy(job => job.Status)
            .Select(group => new { Status = group.Key, Count = group.Count() })
            .ToListAsync(cancellationToken);

        IReadOnlyDictionary<JobStatus, int> counts = Enum.GetValues<JobStatus>()
            .ToDictionary(status => status, status => rows.FirstOrDefault(row => row.Status == status)?.Count ?? 0);
        return ServiceResult<IReadOnlyDictionary<JobStatus, int>>.Ok(counts);
    }

    public async Task<ServiceResult<PagedResponse<JobListItemResponse>>> ListAsync(
        string userId,
        JobStatus? status,
        string? search,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        var employer = await GetAuthorizedEmployerAsync(userId, cancellationToken);
        if (employer is null)
        {
            return ServiceResult<PagedResponse<JobListItemResponse>>.Fail(ServiceErrorType.Unauthorized, "Employer membership is not active or the company is not approved.");
        }

        page = Math.Max(page, 1);
        pageSize = Math.Clamp(pageSize, 1, 100);

        var (items, total) = await jobRepository.ListOwnedAsync(employer.CompanyProfileId, status, search, page, pageSize, cancellationToken);

        return ServiceResult<PagedResponse<JobListItemResponse>>.Ok(new PagedResponse<JobListItemResponse>
        {
            Items = items,
            TotalCount = total,
            Page = page,
            PageSize = pageSize
        });
    }

    public async Task<ServiceResult<JobDetailResponse>> GetAsync(
        string userId,
        int id,
        CancellationToken cancellationToken = default)
    {
        var employer = await GetAuthorizedEmployerAsync(userId, cancellationToken);
        if (employer is null)
        {
            return ServiceResult<JobDetailResponse>.Fail(ServiceErrorType.Unauthorized, "Employer membership is not active or the company is not approved.");
        }

        return await GetDetailAsync(employer.CompanyProfileId, id, cancellationToken);
    }

    public async Task<ServiceResult<PagedResponse<PublicJobListItemResponse>>> BrowsePublishedAsync(
        string? keyword,
        string? city,
        string? skill,
        int? companyId,
        JobType? jobType,
        int? categoryId,
        decimal? salaryMin,
        decimal? salaryMax,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        page = Math.Max(page, 1);
        pageSize = Math.Clamp(pageSize, 1, 100);

        if (salaryMin.HasValue && salaryMax.HasValue && salaryMin.Value > salaryMax.Value)
        {
            return ServiceResult<PagedResponse<PublicJobListItemResponse>>.Fail(
                ServiceErrorType.Validation, "Salary minimum cannot be greater than salary maximum.");
        }

        if (salaryMin.HasValue && salaryMin.Value < 0 || salaryMax.HasValue && salaryMax.Value < 0)
        {
            return ServiceResult<PagedResponse<PublicJobListItemResponse>>.Fail(
                ServiceErrorType.Validation, "Salary cannot be negative.");
        }

        var (items, total) = await jobRepository.BrowsePublishedAsync(keyword, city, skill, companyId, jobType, categoryId, salaryMin, salaryMax, page, pageSize, cancellationToken);

        return ServiceResult<PagedResponse<PublicJobListItemResponse>>.Ok(new PagedResponse<PublicJobListItemResponse>
        {
            Items = items,
            TotalCount = total,
            Page = page,
            PageSize = pageSize
        });
    }

    public async Task<ServiceResult<IReadOnlyList<JobCategoryDto>>> GetCategoriesAsync(
        CancellationToken cancellationToken = default)
    {
        var categories = await dbContext.JobCategories
            .AsNoTracking()
            .OrderBy(category => category.Name)
            .Select(category => new JobCategoryDto(category.Id, category.Name))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return ServiceResult<IReadOnlyList<JobCategoryDto>>.Ok(categories);
    }

    public async Task<ServiceResult<JobDetailResponse>> GetPublishedAsync(
        int id,
        CancellationToken cancellationToken = default)
    {
        if (id <= 0)
        {
            return ServiceResult<JobDetailResponse>.Fail(ServiceErrorType.NotFound, "Job not found.");
        }

        var job = await jobRepository.GetPublishedByIdAsync(id, cancellationToken);
        if (job is null)
        {
            return ServiceResult<JobDetailResponse>.Fail(ServiceErrorType.NotFound, "Job not found.");
        }

        var count = await dbContext.Applications.CountAsync(application => application.JobPostingId == id, cancellationToken);
        return ServiceResult<JobDetailResponse>.Ok(ToDetail(job, count));
    }

    public async Task<ServiceResult<PagedResponse<SavedJobDto>>> GetSavedJobsAsync(
        string? userId,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        page = Math.Max(page, 1);
        pageSize = Math.Clamp(pageSize, 1, 100);

        var candidateId = await GetCandidateIdAsync(userId, cancellationToken);
        if (candidateId is null)
        {
            return ServiceResult<PagedResponse<SavedJobDto>>.Fail(
                ServiceErrorType.Unauthorized, "Candidate profile not found.");
        }

        var now = clock.GetUtcNow().UtcDateTime;
        IQueryable<int> visibleJobIds = dbContext.JobPostings
            .AsNoTracking()
            .Where(JobVisibility.OpenToCandidates(now))
            .Select(job => job.Id);

        var baseQuery = dbContext.SavedJobs
            .AsNoTracking()
            .Where(saved => saved.CandidateId == candidateId && visibleJobIds.Contains(saved.JobPostingId));

        var total = await baseQuery.CountAsync(cancellationToken);
        var offset = (long)(page - 1) * pageSize;
        var items = offset >= total
            ? new List<SavedJobDto>()
            : await baseQuery
            .OrderByDescending(saved => saved.SavedAt)
            .ThenByDescending(saved => saved.JobPostingId)
            .Skip((int)offset)
            .Take(pageSize)
            .Select(saved => new SavedJobDto(
                saved.JobPostingId,
                saved.JobPosting.Title,
                saved.JobPosting.Company.CompanyName,
                saved.JobPosting.Company.Location,
                saved.JobPosting.SalaryMin,
                saved.JobPosting.SalaryMax,
                saved.JobPosting.JobType,
                saved.JobPosting.ExpiryDate,
                saved.JobPosting.Status,
                saved.SavedAt))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return ServiceResult<PagedResponse<SavedJobDto>>.Ok(new PagedResponse<SavedJobDto>
        {
            Items = items,
            TotalCount = total,
            Page = page,
            PageSize = pageSize
        });
    }

    public async Task<ServiceResult<bool>> IsSavedAsync(
        string? userId,
        int jobId,
        CancellationToken cancellationToken = default)
    {
        var candidateId = await GetCandidateIdAsync(userId, cancellationToken);
        if (candidateId is null)
        {
            return ServiceResult<bool>.Ok(false);
        }

        var saved = await dbContext.SavedJobs
            .AsNoTracking()
            .AnyAsync(row => row.CandidateId == candidateId && row.JobPostingId == jobId, cancellationToken)
            .ConfigureAwait(false);

        return ServiceResult<bool>.Ok(saved);
    }

    public async Task<ServiceResult<bool>> SaveJobAsync(
        string? userId,
        int jobId,
        CancellationToken cancellationToken = default)
    {
        var candidateId = await GetCandidateIdAsync(userId, cancellationToken);
        if (candidateId is null)
        {
            return ServiceResult<bool>.Fail(ServiceErrorType.Unauthorized, "Candidate profile not found.");
        }

        var now = clock.GetUtcNow().UtcDateTime;
        var isOpen = await dbContext.JobPostings
            .AsNoTracking()
            .Where(JobVisibility.OpenToCandidates(now))
            .AnyAsync(job => job.Id == jobId, cancellationToken)
            .ConfigureAwait(false);

        if (!isOpen)
        {
            return ServiceResult<bool>.Fail(ServiceErrorType.NotFound, "Job not found.");
        }

        if (await dbContext.SavedJobs.AnyAsync(
                row => row.CandidateId == candidateId && row.JobPostingId == jobId, cancellationToken)
            .ConfigureAwait(false))
        {
            return ServiceResult<bool>.Ok(true);
        }

        dbContext.SavedJobs.Add(new SavedJob
        {
            CandidateId = candidateId.Value,
            JobPostingId = jobId,
            SavedAt = now
        });

        try
        {
            await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException)
        {
            // A concurrent save from the same candidate wins; the bookmark still exists.
            foreach (var entry in dbContext.ChangeTracker.Entries<SavedJob>()
                         .Where(entry => entry.State == EntityState.Added)
                         .ToList())
            {
                entry.State = EntityState.Detached;
            }

            var exists = await dbContext.SavedJobs
                .AsNoTracking()
                .AnyAsync(row => row.CandidateId == candidateId && row.JobPostingId == jobId, cancellationToken)
                .ConfigureAwait(false);
            if (!exists)
            {
                throw;
            }
        }

        return ServiceResult<bool>.Ok(true);
    }

    public async Task<ServiceResult<bool>> UnsaveJobAsync(
        string? userId,
        int jobId,
        CancellationToken cancellationToken = default)
    {
        var candidateId = await GetCandidateIdAsync(userId, cancellationToken);
        if (candidateId is null)
        {
            return ServiceResult<bool>.Fail(ServiceErrorType.Unauthorized, "Candidate profile not found.");
        }

        await dbContext.SavedJobs
            .Where(row => row.CandidateId == candidateId && row.JobPostingId == jobId)
            .ExecuteDeleteAsync(cancellationToken)
            .ConfigureAwait(false);

        return ServiceResult<bool>.Ok(true);
    }

    private async Task<int?> GetCandidateIdAsync(string? userId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            return null;
        }

        var candidateId = await dbContext.Candidates
            .AsNoTracking()
            .Where(candidate => candidate.UserId == userId)
            .Select(candidate => candidate.Id)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        return candidateId == 0 ? null : candidateId;
    }

    private async Task<ServiceResult<JobDetailResponse>> GetDetailAsync(
        int companyId,
        int jobId,
        CancellationToken cancellationToken)
    {
        var job = await jobRepository.GetByIdOwnedAsync(jobId, companyId, includeDetails: true, cancellationToken);
        if (job is null)
        {
            return ServiceResult<JobDetailResponse>.Fail(ServiceErrorType.NotFound, "Job not found.");
        }

        var count = await dbContext.Applications.CountAsync(application => application.JobPostingId == jobId, cancellationToken);
        return ServiceResult<JobDetailResponse>.Ok(ToDetail(job, count));
    }

    // Alerting is best-effort after the publish is saved: a failure must never roll back or
    // hide a job that is already Published, but it is always logged with the job id.
    // With a scope factory (production DI) the fan-out runs on a background scope so scoring
    // every candidate never blocks the publish request; per-candidate commits plus the
    // already-notified dedupe make a retry of the whole job safe and resumable.
    private async Task TryNotifyPublishedAsync(int jobId, CancellationToken cancellationToken)
    {
        if (scopeFactory is null)
        {
            try
            {
                await jobAlertService.NotifyForPublishedJobAsync(jobId, cancellationToken);
            }
            catch (Exception exception)
            {
                logger.LogError(
                    exception,
                    "Job alert generation failed for published job {JobId}; the job remains published.",
                    jobId);
            }

            return;
        }

        _ = Task.Run(async () =>
        {
            for (var attempt = 1; attempt <= 3; attempt++)
            {
                try
                {
                    await using var scope = scopeFactory.CreateAsyncScope();
                    var alerts = scope.ServiceProvider.GetRequiredService<IJobAlertService>();
                    await alerts.NotifyForPublishedJobAsync(jobId, CancellationToken.None);
                    return;
                }
                catch (Exception exception)
                {
                    logger.LogError(
                        exception,
                        "Job alert generation failed for published job {JobId} (attempt {Attempt} of 3); the job remains published.",
                        jobId, attempt);
                }
            }
        });
    }

    private Task<global::hotjob.Models.Users.Employer?> GetAuthorizedEmployerAsync(string userId, CancellationToken cancellationToken) =>
        dbContext.Employers
            .Include(employer => employer.Company)
            .FirstOrDefaultAsync(
                employer => employer.UserId == userId
                    && employer.MembershipStatus == MembershipStatus.Active
                    && employer.IsActive
                    && employer.Company.Status == CompanyStatus.Approved
                    && employer.Company.IsActive,
                cancellationToken);

    private Task<JobStatus?> ReloadJobStatusAsync(
        int jobId,
        int companyProfileId,
        CancellationToken cancellationToken) =>
        dbContext.JobPostings
            .AsNoTracking()
            .Where(row => row.Id == jobId && row.CompanyProfileId == companyProfileId)
            .Select(row => (JobStatus?)row.Status)
            .FirstOrDefaultAsync(cancellationToken);

    private static void Normalize(CreateJobRequest request)
    {
        request.Title = request.Title?.Trim() ?? string.Empty;
        request.Description = request.Description?.Trim() ?? string.Empty;
        request.CategoryIds = request.CategoryIds?.Distinct().ToList() ?? new List<int>();
        request.Skills = DistinctSkills(request.Skills ?? new List<JobSkillInput>());
        if (request.ExpiryDate.HasValue)
        {
            // A date picked in the Vietnam UI means that whole Vietnam day; an instant from the API keeps its exact time.
            request.ExpiryDate = request.ExpiryDate.Value.Kind == DateTimeKind.Unspecified
                ? VietnamTime.FromVietnam(request.ExpiryDate.Value.Date.AddDays(1))
                : VietnamTime.NormalizeToUtc(request.ExpiryDate.Value);
        }
    }

    private static List<JobSkillInput> DistinctSkills(List<JobSkillInput> skills) =>
        skills.GroupBy(skill => skill.SkillId).Select(group => group.Last()).ToList();

    /// <summary>Free text, pay and job type are what an admin vets; any change to them needs a new review.</summary>
    private static bool ReviewedContentChanged(JobPosting job, CreateJobRequest request) =>
        !string.Equals(job.Title, request.Title.Trim(), StringComparison.Ordinal)
        || !string.Equals(job.Description, request.Description.Trim(), StringComparison.Ordinal)
        || job.SalaryMin != request.SalaryMin
        || job.SalaryMax != request.SalaryMax
        || job.JobType != request.JobType;

    private async Task<List<string>> ValidateAsync(CreateJobRequest request, CancellationToken cancellationToken)
    {
        var errors = new List<string>();

        var validationResults = new List<ValidationResult>();
        Validator.TryValidateObject(request, new ValidationContext(request), validationResults, validateAllProperties: true);
        errors.AddRange(validationResults.Select(result => result.ErrorMessage).OfType<string>());

        if (string.IsNullOrWhiteSpace(request.Title))
        {
            errors.Add("Title is required.");
        }

        if (string.IsNullOrWhiteSpace(request.Description))
        {
            errors.Add("Description is required.");
        }

        if (request.SalaryMin.HasValue && request.SalaryMax.HasValue && request.SalaryMax < request.SalaryMin)
        {
            errors.Add("SalaryMax must be greater than or equal to SalaryMin.");
        }

        if (request.ExpiryDate.HasValue && request.ExpiryDate.Value <= clock.GetUtcNow().UtcDateTime)
        {
            errors.Add("ExpiryDate must be in the future.");
        }

        if (!Enum.IsDefined(request.JobType))
        {
            errors.Add("A valid job type is required.");
        }

        var status = request.Status ?? JobStatus.Draft;
        if (status is not JobStatus.Draft and not JobStatus.Published)
        {
            errors.Add("Only Draft or Published status is allowed. Close a job via DELETE.");
        }

        if (request.Skills.Count > 100)
        {
            errors.Add("At most 100 skills are allowed.");
        }

        if (request.CategoryIds.Count > 100)
        {
            errors.Add("At most 100 categories are allowed.");
        }

        errors.AddRange(ValidateSkillRequirements(request.Skills));
        errors.AddRange(await MissingSkillsAsync(request.Skills.Select(skill => skill.SkillId).ToList(), cancellationToken));
        errors.AddRange(await MissingCategoriesAsync(request.CategoryIds, cancellationToken));

        return errors.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static List<string> ValidateSkillRequirements(List<JobSkillInput> skills)
    {
        var errors = new List<string>();
        foreach (var skill in skills)
        {
            if (skill.ImportanceWeight is < 0 or > 10)
            {
                errors.Add($"ImportanceWeight for skill {skill.SkillId} must be between 0 and 10.");
            }

            if (skill.MinYears is < 0 or > 50)
            {
                errors.Add($"MinYears for skill {skill.SkillId} must be between 0 and 50.");
            }
        }

        return errors;
    }

    private async Task<List<string>> MissingSkillsAsync(List<int> skillIds, CancellationToken cancellationToken)
    {
        if (skillIds.Count == 0)
        {
            return new List<string>();
        }

        var found = await dbContext.Skills
            .Where(skill => skillIds.Contains(skill.Id))
            .Select(skill => skill.Id)
            .ToListAsync(cancellationToken);
        return skillIds.Except(found).Select(id => $"Skill {id} does not exist.").ToList();
    }

    private async Task<List<string>> MissingCategoriesAsync(List<int> categoryIds, CancellationToken cancellationToken)
    {
        if (categoryIds.Count == 0)
        {
            return new List<string>();
        }

        var found = await dbContext.JobCategories
            .Where(category => categoryIds.Contains(category.Id))
            .Select(category => category.Id)
            .ToListAsync(cancellationToken);
        return categoryIds.Except(found).Select(id => $"Category {id} does not exist.").ToList();
    }

    private static void ReplaceCategories(JobPosting job, List<int> categoryIds)
    {
        var wanted = categoryIds.ToHashSet();
        foreach (var mapping in job.CategoryMappings.Where(mapping => !wanted.Contains(mapping.JobCategoryId)).ToList())
        {
            job.CategoryMappings.Remove(mapping);
        }

        var existing = job.CategoryMappings.Select(mapping => mapping.JobCategoryId).ToHashSet();
        foreach (var categoryId in wanted.Where(id => !existing.Contains(id)))
        {
            job.CategoryMappings.Add(new JobCategoryMapping { JobPostingId = job.Id, JobCategoryId = categoryId });
        }
    }

    private static bool ReplaceSkills(JobPosting job, List<JobSkillInput> skills)
    {
        var wanted = skills.ToDictionary(
            skill => skill.SkillId,
            skill => (skill.ImportanceWeight, skill.MinYears));
        var changed = job.JobSkills.Count != wanted.Count
            || job.JobSkills.Any(jobSkill => !wanted.TryGetValue(jobSkill.SkillId, out var value)
                || value.ImportanceWeight != jobSkill.ImportanceWeight
                || value.MinYears != jobSkill.MinYears);

        foreach (var jobSkill in job.JobSkills.Where(jobSkill => !wanted.ContainsKey(jobSkill.SkillId)).ToList())
        {
            job.JobSkills.Remove(jobSkill);
        }

        foreach (var jobSkill in job.JobSkills)
        {
            var value = wanted[jobSkill.SkillId];
            jobSkill.ImportanceWeight = value.ImportanceWeight;
            jobSkill.MinYears = value.MinYears;
        }

        var existing = job.JobSkills.Select(jobSkill => jobSkill.SkillId).ToHashSet();
        foreach (var (skillId, value) in wanted.Where(pair => !existing.Contains(pair.Key)))
        {
            job.JobSkills.Add(new JobSkill
            {
                JobPostingId = job.Id,
                SkillId = skillId,
                ImportanceWeight = value.ImportanceWeight,
                MinYears = value.MinYears
            });
        }

        return changed;
    }

    private async Task InvalidateMatchScoresAsync(int jobId, CancellationToken cancellationToken)
    {
        // ponytail: delete instead of stamping — the next job view recomputes and upserts.
        await dbContext.MatchScores
            .Where(score => score.JobPostingId == jobId)
            .ExecuteDeleteAsync(cancellationToken);
    }

    // A parallel quota winner surfaces as a deadlock/lock failure, never as a second job.
    // MySQL is matched by error code (1205 lock wait timeout, 1213 deadlock); SQLite (tests only)
    // has no error-code dependency here, so its lock messages are matched instead.
    private static bool IsQuotaRace(Exception exception)
    {
        if (exception is not (DbUpdateException or DbException))
        {
            return false;
        }

        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is MySqlException mySql
                && mySql.ErrorCode is MySqlErrorCode.LockWaitTimeout or MySqlErrorCode.LockDeadlock)
            {
                return true;
            }

            if (current.Message.Contains("database is locked", StringComparison.OrdinalIgnoreCase)
                || current.Message.Contains("database table is locked", StringComparison.OrdinalIgnoreCase)
                || current.Message.Contains("database schema is locked", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    // A rolled-back save leaves the job graph Added/Modified (or Unchanged with phantom values
    // after a successful in-transaction save) in this scoped context; detach it so a later
    // unrelated SaveChanges in the same circuit cannot flush work the transaction rejected.
    private void DetachJobGraph(JobPosting job)
    {
        foreach (var entry in dbContext.ChangeTracker.Entries<JobSkill>()
            .Where(e => e.Entity.JobPostingId == job.Id || job.JobSkills.Contains(e.Entity)).ToList())
            entry.State = EntityState.Detached;
        foreach (var entry in dbContext.ChangeTracker.Entries<JobCategoryMapping>()
            .Where(e => e.Entity.JobPostingId == job.Id || job.CategoryMappings.Contains(e.Entity)).ToList())
            entry.State = EntityState.Detached;
        var jobEntry = dbContext.ChangeTracker.Entries<JobPosting>()
            .FirstOrDefault(e => ReferenceEquals(e.Entity, job));
        if (jobEntry is not null)
            jobEntry.State = EntityState.Detached;
    }

    private static string JobSlotLimitMessage(EmployerEntitlement entitlement) =>
        $"You have used all {entitlement.ActiveJobCount}/{entitlement.JobQuota} job slots on your plan. Upgrade to post more.";

    private static JobDetailResponse ToDetail(JobPosting job, int applicationsCount) =>
        new(
            job.Id,
            job.CompanyProfileId,
            job.Title,
            job.Description,
            job.SalaryMin,
            job.SalaryMax,
            job.ExperienceRequired,
            job.JobType,
            job.ExpiryDate,
            job.Status,
            job.Company?.CompanyName ?? string.Empty,
            job.JobSkills.Select(jobSkill => new JobSkillDto(
                jobSkill.SkillId,
                jobSkill.Skill?.Name ?? string.Empty,
                jobSkill.ImportanceWeight,
                jobSkill.MinYears)).ToList(),
            job.CategoryMappings.Select(mapping => new JobCategoryDto(mapping.JobCategoryId, mapping.Category?.Name ?? string.Empty)).ToList(),
            applicationsCount,
            job.CreatedAt,
            job.Company?.Location,
            job.FeaturedUntil,
            job.SubmittedForApprovalAt,
            job.ReviewedAt,
            job.RejectionReason,
            job.ModerationReason);

    public async Task<ServiceResult<PagedResponse<SkillMatchJobListItemDto>>> GetJobsMatchingResumeAsync(
        string userId,
        int resumeId,
        string? city,
        JobType? jobType,
        int minSkillMatches,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        page = Math.Max(page, 1);
        pageSize = Math.Clamp(pageSize, 1, 100);
        minSkillMatches = Math.Clamp(minSkillMatches, 1, 50);

        var resume = await dbContext.Resumes
            .AsNoTracking()
            .FirstOrDefaultAsync(r => r.Id == resumeId, cancellationToken)
            .ConfigureAwait(false);

        if (resume is null || resume.CandidateId == 0)
        {
            return ServiceResult<PagedResponse<SkillMatchJobListItemDto>>.Fail(
                ServiceErrorType.NotFound,
                "Resume not found.");
        }

        var ownerUserId = await dbContext.Candidates
            .Where(candidate => candidate.Id == resume.CandidateId)
            .Select(candidate => candidate.UserId)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        if (ownerUserId != userId)
        {
            return ServiceResult<PagedResponse<SkillMatchJobListItemDto>>.Fail(
                ServiceErrorType.NotFound,
                "Resume not found.");
        }

        var now = clock.GetUtcNow().UtcDateTime;
        var resumeSkillIds = await dbContext.ResumeSkills
            .AsNoTracking()
            .Where(resumeSkill => resumeSkill.ResumeId == resumeId)
            .Select(resumeSkill => resumeSkill.SkillId)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        if (resumeSkillIds.Count == 0)
        {
            return ServiceResult<PagedResponse<SkillMatchJobListItemDto>>.Ok(
                new PagedResponse<SkillMatchJobListItemDto>
                {
                    Items = Array.Empty<SkillMatchJobListItemDto>(),
                    TotalCount = 0,
                    Page = page,
                    PageSize = pageSize
                });
        }

        var query = dbContext.JobPostings
            .AsNoTracking()
            .Where(JobVisibility.OpenToCandidates(now))
            .Where(job => job.JobSkills.Any(jobSkill => resumeSkillIds.Contains(jobSkill.SkillId)));

        if (!string.IsNullOrWhiteSpace(city))
        {
            var cityTerm = city.Trim();
            if (cityTerm.Length > 200) cityTerm = cityTerm[..200];
            query = query.Where(job => job.Company.Location != null
                && EF.Functions.Like(job.Company.Location, SqlLike.Contains(cityTerm), SqlLike.EscapeCharacter));
        }

        if (jobType.HasValue)
        {
            query = query.Where(job => job.JobType == jobType.Value);
        }

        var projected = query
            .Select(job => new
            {
                job.Id,
                job.Title,
                CompanyName = job.Company.CompanyName,
                Location = job.Company.Location,
                job.SalaryMin,
                job.SalaryMax,
                job.ExperienceRequired,
                job.JobType,
                job.ExpiryDate,
                MatchedSkillCount = job.JobSkills.Count(
                    jobSkill => resumeSkillIds.Contains(jobSkill.SkillId)),
                TotalSkillCount = job.JobSkills.Count(),
                TotalWeight = job.JobSkills.Sum(jobSkill => jobSkill.ImportanceWeight),
                // Same per-skill credit ScoreAsync applies: full when MinYears is not positive, else
                // capped at resumeYears/MinYears — so projection ranking matches displayed scores.
                MatchedWeight = job.JobSkills
                    .Where(jobSkill => resumeSkillIds.Contains(jobSkill.SkillId))
                    .Sum(jobSkill => jobSkill.ImportanceWeight *
                        (jobSkill.MinYears <= 0
                            ? 1d
                            : Math.Min(1d, (double)dbContext.ResumeSkills
                                .Where(resumeSkill => resumeSkill.ResumeId == resumeId && resumeSkill.SkillId == jobSkill.SkillId)
                                .Select(resumeSkill => resumeSkill.YearsOfExperience)
                                .FirstOrDefault() / jobSkill.MinYears))),
                // Legacy model-based/old-rule rows are not skill coverage: never rank
                // or display them here until the candidate score path refreshes them.
                MatchPercentage = job.MatchScores
                    .Where(score => score.ResumeId == resumeId
                        && score.AlgorithmUsed == MatchScore.CoverageAlgorithm)
                    .Select(score => (double?)score.MatchPercentage)
                    .FirstOrDefault(),
                job.CreatedAt,
                job.FeaturedUntil
            })
            .Where(row => row.MatchedSkillCount >= minSkillMatches);

        var total = await projected.CountAsync(cancellationToken).ConfigureAwait(false);
        var offset = (long)(page - 1) * pageSize;
        if (offset >= total)
        {
            return ServiceResult<PagedResponse<SkillMatchJobListItemDto>>.Ok(
                new PagedResponse<SkillMatchJobListItemDto>
                {
                    TotalCount = total,
                    Page = page,
                    PageSize = pageSize
                });
        }

        var rows = await projected
            // Coverage percentage ranks first (as on the Jobs list badge); matched count only breaks ties.
            // Unscored jobs fall back to weighted coverage computed in this projection (the same
            // weights ScoreAsync uses), so ranking matches the Jobs list without ensuring
            // a row for every matching job before paging.
            .OrderByDescending(row => row.MatchPercentage ?? (row.TotalWeight > 0
                ? 100d * row.MatchedWeight / row.TotalWeight
                : row.TotalSkillCount > 0 ? 100d * row.MatchedSkillCount / row.TotalSkillCount : 0d))
            .ThenByDescending(row => row.MatchedSkillCount)
            .ThenByDescending(row => row.CreatedAt)
            .ThenByDescending(row => row.Id)
            .Skip((int)offset)
            .Take(pageSize)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var jobIds = rows.Select(row => row.Id).ToList();

        var matchedSkillRows = await dbContext.JobSkills
            .AsNoTracking()
            .Where(jobSkill => jobIds.Contains(jobSkill.JobPostingId)
                && resumeSkillIds.Contains(jobSkill.SkillId))
            .Select(jobSkill => new
            {
                jobSkill.JobPostingId,
                jobSkill.SkillId,
                SkillName = jobSkill.Skill.Name
            })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var skillsByJob = matchedSkillRows
            .GroupBy(row => row.JobPostingId)
            .ToDictionary(
                group => group.Key,
                group => (IReadOnlyList<MatchedSkillDto>)group
                    .OrderBy(row => row.SkillName)
                    .Select(row => new MatchedSkillDto(row.SkillId, row.SkillName))
                    .ToList());

        // Persist real coverage only for the returned page (bounded work); display falls
        // back to the stored row, then the ensured value, else null as before.
        var ensuredPercentages = new Dictionary<int, double>();
        if (matchScoreService is not null && rows.Count > 0)
        {
            var storedJobIds = await dbContext.MatchScores
                .AsNoTracking()
                .Where(score => score.ResumeId == resumeId
                    && jobIds.Contains(score.JobPostingId)
                    && score.AlgorithmUsed == MatchScore.CoverageAlgorithm)
                .Select(score => score.JobPostingId)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            foreach (var jobId in jobIds.Except(storedJobIds))
            {
                var ensured = await matchScoreService.EnsureCoverageAsync(resume.CandidateId, jobId, resumeId, cancellationToken).ConfigureAwait(false);
                if (ensured.Success && ensured.Data is { Available: true } dto)
                {
                    ensuredPercentages[jobId] = dto.MatchPercentage;
                }
            }
        }

        var items = new List<SkillMatchJobListItemDto>();
        foreach (var row in rows)
        {
            double? percentage = row.MatchPercentage;
            if (percentage is null && ensuredPercentages.TryGetValue(row.Id, out var ensuredPercentage))
            {
                percentage = ensuredPercentage;
            }

            items.Add(new SkillMatchJobListItemDto(
                row.Id,
                row.Title,
                row.CompanyName,
                row.Location,
                row.SalaryMin,
                row.SalaryMax,
                row.ExperienceRequired,
                row.JobType,
                row.ExpiryDate,
                row.MatchedSkillCount,
                skillsByJob.GetValueOrDefault(row.Id) ?? Array.Empty<MatchedSkillDto>(),
                percentage,
                row.CreatedAt,
                row.FeaturedUntil));
        }

        return ServiceResult<PagedResponse<SkillMatchJobListItemDto>>.Ok(
            new PagedResponse<SkillMatchJobListItemDto>
            {
                Items = items,
                TotalCount = total,
                Page = page,
                PageSize = pageSize
            });
    }
}
