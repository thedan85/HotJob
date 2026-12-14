using System.Data;
using System.Text.Json;
using hotjob.Data;
using hotjob.DTOs.Candidate;
using hotjob.Models;
using hotjob.Models.Application;
using hotjob.Models.Job;
using hotjob.Models.Users;
using hotjob.Services.Common;
using hotjob.Services.Admin;
using hotjob.Services.Notifications;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace hotjob.Services.Candidate;

/// <summary>
/// Apply and withdraw rules for a signed-in candidate. Ownership is checked by
/// candidate profile id on every write, so ids from another account are a
/// not-found rather than a cross-tenant edit.
/// </summary>
public sealed class ApplicationService(
    ApplicationDbContext dbContext,
    TimeProvider timeProvider,
    ILogger<ApplicationService> logger,
    INotificationBroadcaster? broadcaster = null) : IApplicationService
{
    public async Task<ServiceResult<ApplyContextDto>> GetApplyContextAsync(
        string? userId,
        int jobId,
        CancellationToken cancellationToken = default)
    {
        var candidate = await ResolveCandidateAsync(userId, cancellationToken);
        if (!candidate.Success)
            return ServiceResult<ApplyContextDto>.Fail(candidate.ErrorType!.Value, candidate.Errors);

        var resumes = await dbContext.Resumes
            .AsNoTracking()
            .Where(resume => resume.CandidateId == candidate.Data.Id)
            .OrderByDescending(resume => resume.IsPrimary)
            .ThenByDescending(resume => resume.CreatedAt)
            .ThenByDescending(resume => resume.Id)
            .Select(resume => new ResumeOptionDto(resume.Id, resume.Title, resume.IsPrimary, resume.FileUrl))
            .ToListAsync(cancellationToken);

        var application = await dbContext.Applications
            .AsNoTracking()
            .Where(row => row.JobPostingId == jobId && row.CandidateId == candidate.Data.Id)
            .Select(row => new { row.Id, row.CurrentStatus, row.AppliedAt })
            .FirstOrDefaultAsync(cancellationToken);

        // Only an active application blocks applying again; a Withdrawn/Rejected
        // row is revived by ApplyAsync instead of blocking forever.
        var alreadyApplied = application is not null
            && application.CurrentStatus is not (ApplicationStatus.Withdrawn or ApplicationStatus.Rejected);

        return ServiceResult<ApplyContextDto>.Ok(new ApplyContextDto
        {
            AlreadyApplied = alreadyApplied,
            ApplicationId = application?.Id,
            CurrentStatus = application?.CurrentStatus,
            AppliedAt = application?.AppliedAt,
            Resumes = resumes
        });
    }

    public async Task<ServiceResult<ApplyResultDto>> ApplyAsync(
        string? userId,
        int jobId,
        int resumeId,
        string? coverLetter,
        CancellationToken cancellationToken = default)
    {
        var candidate = await ResolveCandidateAsync(userId, cancellationToken);
        if (!candidate.Success)
            return ServiceResult<ApplyResultDto>.Fail(candidate.ErrorType!.Value, candidate.Errors);

        var normalizedCoverLetter = Normalize(coverLetter);
        if (normalizedCoverLetter?.Length > 2000)
        {
            return ServiceResult<ApplyResultDto>.Fail(
                ServiceErrorType.Validation, "Cover letter must be at most 2000 characters.");
        }

        var job = await dbContext.JobPostings
            .AsNoTracking()
            .Where(row => row.Id == jobId)
            .WhereCompanyApproved()
            .Select(row => new
            {
                row.Id,
                row.Status,
                row.ExpiryDate,
                row.CompanyProfileId,
                row.Title,
                row.ExperienceRequired,
                // Same company rule as JobVisibility.OpenToCandidates: approved and not deactivated.
                CompanyOpen = row.Company.Status == CompanyStatus.Approved && row.Company.IsActive
            })
            .FirstOrDefaultAsync(cancellationToken);
        if (job is null)
            return ServiceResult<ApplyResultDto>.Fail(ServiceErrorType.NotFound, "Job not found.");
        if (job.Status != JobStatus.Published || !job.CompanyOpen)
        {
            return ServiceResult<ApplyResultDto>.Fail(
                ServiceErrorType.Conflict, "This job is not accepting applications.");
        }

        var now = timeProvider.GetUtcNow().UtcDateTime;
        if (job.ExpiryDate is { } expiry && EffectiveExpiry(expiry) <= now)
        {
            return ServiceResult<ApplyResultDto>.Fail(
                ServiceErrorType.Conflict, "This job is no longer accepting applications.");
        }

        // Dual-profile accounts must not apply to their own company's jobs.
        var isOwnCompanyEmployer = await dbContext.Employers
            .AsNoTracking()
            .AnyAsync(employer => employer.UserId == candidate.Data.UserId
                && employer.CompanyProfileId == job.CompanyProfileId
                && employer.MembershipStatus == MembershipStatus.Active
                && employer.IsActive
                && dbContext.Users.Any(user => user.Id == employer.UserId && user.IsActive),
                cancellationToken);
        if (isOwnCompanyEmployer)
        {
            return ServiceResult<ApplyResultDto>.Fail(
                ServiceErrorType.Conflict, "You cannot apply to a job at your own company.");
        }

        var resume = await dbContext.Resumes
            .AsNoTracking()
            .Include(row => row.Educations)
            .Include(row => row.WorkExperiences)
            .Include(row => row.ResumeSkills).ThenInclude(row => row.Skill)
            .FirstOrDefaultAsync(
                row => row.Id == resumeId && row.CandidateId == candidate.Data.Id,
                cancellationToken);
        if (resume is null)
            return ServiceResult<ApplyResultDto>.Fail(ServiceErrorType.NotFound, "Resume not found.");

        var snapshot = new ResumeSnapshot(
            resume.Title,
            resume.Summary,
            resume.FileUrl,
            resume.Educations
                .OrderBy(entry => entry.Id)
                .Select(entry => new SnapshotEducation(
                    entry.SchoolName, entry.Major, entry.StartDate, entry.EndDate, entry.Gpa, entry.Description))
                .ToArray(),
            resume.WorkExperiences
                .OrderBy(entry => entry.Id)
                .Select(entry => new SnapshotWorkExperience(
                    entry.CompanyName, entry.JobTitle, entry.StartDate, entry.EndDate, entry.Description))
                .ToArray(),
            resume.ResumeSkills
                .OrderBy(entry => entry.SkillId)
                .Select(entry => new SnapshotSkill(entry.SkillId, entry.Skill.Name, entry.YearsOfExperience))
                .ToArray());

        // Only an active application blocks applying again; a Withdrawn/Rejected
        // row is revived below (the unique (job, candidate) index is unchanged).
        var existingStatus = await dbContext.Applications
            .AsNoTracking()
            .Where(row => row.JobPostingId == jobId && row.CandidateId == candidate.Data.Id)
            .Select(row => (ApplicationStatus?)row.CurrentStatus)
            .FirstOrDefaultAsync(cancellationToken);
        if (existingStatus is { } activeStatus
            && activeStatus is not (ApplicationStatus.Withdrawn or ApplicationStatus.Rejected))
            return DuplicateApplication();

        // Resolve the audience server-side and dedupe by ordinal user id. Inactive
        // employers and disabled accounts are excluded from generated messages.
        var employerUserIds = await hotjob.Services.Admin.CompanyMemberNotifier.ResolveCompanyRecipientIdsAsync(
            dbContext, job.CompanyProfileId, cancellationToken);
        var notificationTitle = NotificationText.Title($"New application for {job.Title}");
        var notificationContent = NotificationText.Content(
            $"{candidate.Data.FullName} applied for \"{job.Title}\" with the resume \"{resume.Title}\".");

        // READ COMMITTED on purpose: LockCandidateAndRecheckAsync's plain account SELECT
        // below establishes the transaction snapshot before the company FOR SHARE and job
        // locks are taken. Under the default REPEATABLE READ that snapshot would keep
        // showing Approved/Published in the recheck even when an admin decision or close
        // committed while this transaction waited on those locks, letting a surviving
        // open application in. READ COMMITTED gives each statement a fresh snapshot, so
        // the post-lock recheck sees every decision committed before the locks released.
        await using var transaction = await dbContext.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        Application? application = null;
        ApplicationStatusHistory? history = null;
        var revivalCancelledInterviews = new List<Interview>();
        var addedNotifications = new List<Notification>();
        var committed = false;

        // Only this call's instances are detached; unrelated tracked work is untouched.
        void DetachOwnedRows()
        {
            if (application is not null && dbContext.Entry(application).State != EntityState.Detached)
                dbContext.Entry(application).State = EntityState.Detached;
            if (history is not null && dbContext.Entry(history).State != EntityState.Detached)
                dbContext.Entry(history).State = EntityState.Detached;
            foreach (var notification in addedNotifications)
                if (dbContext.Entry(notification).State != EntityState.Detached)
                    dbContext.Entry(notification).State = EntityState.Detached;
            foreach (var interview in revivalCancelledInterviews)
                if (dbContext.Entry(interview).State != EntityState.Detached)
                    dbContext.Entry(interview).State = EntityState.Detached;
        }

        try
        {
            if (!await LockCandidateAndRecheckAsync(candidate.Data.Id, candidate.Data.UserId, cancellationToken))
            {
                await transaction.RollbackAsync(cancellationToken);
                return ServiceResult<ApplyResultDto>.Fail(
                    ServiceErrorType.Conflict, "This account can no longer make changes.");
            }

            // Company share lock before the job lock (same company -> job order as the
            // company-rejection cascade): a company decision cannot commit between this
            // recheck and the application insert without being seen on the recheck below.
            await LockCompanyRowAsync(job.CompanyProfileId, cancellationToken);
            await LockJobRowAsync(job.Id, cancellationToken);
            await LockResumeRowAsync(resume.Id, candidate.Data.Id, cancellationToken);

            var currentJob = await dbContext.JobPostings
                .AsNoTracking()
                .Where(row => row.Id == jobId)
                .WhereCompanyApproved()
                .Select(row => new
                {
                    row.Status,
                    row.ExpiryDate,
                    row.ExperienceRequired,
                    CompanyOpen = row.Company.Status == CompanyStatus.Approved && row.Company.IsActive
                })
                .FirstOrDefaultAsync(cancellationToken);
            if (currentJob is null || currentJob.Status != JobStatus.Published || !currentJob.CompanyOpen)
            {
                await transaction.RollbackAsync(cancellationToken);
                return ServiceResult<ApplyResultDto>.Fail(
                    ServiceErrorType.Conflict, "This job is not accepting applications.");
            }
            if (currentJob.ExpiryDate is { } currentExpiry && EffectiveExpiry(currentExpiry) <= now)
            {
                await transaction.RollbackAsync(cancellationToken);
                return ServiceResult<ApplyResultDto>.Fail(
                    ServiceErrorType.Conflict, "This job is no longer accepting applications.");
            }

            var currentResumeRef = await dbContext.Resumes
                .AsNoTracking()
                .Where(row => row.Id == resume.Id && row.CandidateId == candidate.Data.Id)
                .Select(row => new { row.FileUrl })
                .FirstOrDefaultAsync(cancellationToken);
            if (currentResumeRef is null)
            {
                await transaction.RollbackAsync(cancellationToken);
                return ServiceResult<ApplyResultDto>.Fail(ServiceErrorType.NotFound, "Resume not found.");
            }
            if (!string.Equals(currentResumeRef.FileUrl, resume.FileUrl, StringComparison.Ordinal))
            {
                var reloaded = await dbContext.Resumes
                    .AsNoTracking()
                    .Include(row => row.Educations)
                    .Include(row => row.WorkExperiences)
                    .Include(row => row.ResumeSkills).ThenInclude(row => row.Skill)
                    .FirstOrDefaultAsync(
                        row => row.Id == resume.Id && row.CandidateId == candidate.Data.Id,
                        cancellationToken);
                if (reloaded is null)
                {
                    await transaction.RollbackAsync(cancellationToken);
                    return ServiceResult<ApplyResultDto>.Fail(ServiceErrorType.NotFound, "Resume not found.");
                }

                resume = reloaded;
                snapshot = new ResumeSnapshot(
                    resume.Title,
                    resume.Summary,
                    resume.FileUrl,
                    resume.Educations
                        .OrderBy(entry => entry.Id)
                        .Select(entry => new SnapshotEducation(
                            entry.SchoolName, entry.Major, entry.StartDate, entry.EndDate, entry.Gpa, entry.Description))
                        .ToArray(),
                    resume.WorkExperiences
                        .OrderBy(entry => entry.Id)
                        .Select(entry => new SnapshotWorkExperience(
                            entry.CompanyName, entry.JobTitle, entry.StartDate, entry.EndDate, entry.Description))
                        .ToArray(),
                    resume.ResumeSkills
                        .OrderBy(entry => entry.SkillId)
                        .Select(entry => new SnapshotSkill(entry.SkillId, entry.Skill.Name, entry.YearsOfExperience))
                        .ToArray());
            }

            var jobSkills = await dbContext.JobSkills
                .AsNoTracking()
                .Where(skill => skill.JobPostingId == job.Id)
                .OrderBy(skill => skill.SkillId)
                .Select(skill => new { skill.SkillId, skill.ImportanceWeight, skill.MinYears })
                .ToListAsync(cancellationToken);
            var jobSnapshotJson = JsonSerializer.Serialize(new JobSnapshot(
                currentJob.ExperienceRequired,
                jobSkills
                    .Select(skill => new JobSnapshotSkill(skill.SkillId, skill.ImportanceWeight, skill.MinYears))
                    .ToArray()));

            // Revive a Withdrawn/Rejected row in place (unique index unchanged):
            // refresh snapshots/cover letter and add a new history row below,
            // preserving the old history. An active row blocks as a duplicate.
            var existingApplication = await dbContext.Applications
                .FirstOrDefaultAsync(
                    row => row.JobPostingId == job.Id && row.CandidateId == candidate.Data.Id,
                    cancellationToken);
            var isRevival = existingApplication is not null;
            int? previousResumeId = existingApplication?.ResumeId;
            if (existingApplication is not null
                && existingApplication.CurrentStatus is not (ApplicationStatus.Withdrawn or ApplicationStatus.Rejected))
            {
                await transaction.RollbackAsync(cancellationToken);
                return DuplicateApplication();
            }

            if (existingApplication is not null)
            {
                existingApplication.ResumeId = resume.Id;
                existingApplication.CoverLetter = normalizedCoverLetter;
                existingApplication.CurrentStatus = ApplicationStatus.Pending;
                existingApplication.SnapshotSummary = resume.Summary;
                existingApplication.SnapshotFileUrl = resume.FileUrl;
                existingApplication.SnapshotJson = JsonSerializer.Serialize(snapshot);
                existingApplication.JobSnapshotJson = jobSnapshotJson;
                existingApplication.AppliedAt = now;
                existingApplication.IsSynthetic = false;
                // New cycle: prior-cycle interviews stay stamped with the old
                // Cycle and are excluded from current-cycle checks.
                existingApplication.Cycle++;
                application = existingApplication;

                // Cancel orphaned Scheduled interviews from the prior cycle so
                // they cannot be completed/rescheduled under the fresh
                // application; Completed rows stay as prior-cycle history,
                // excluded from current-cycle checks by their stamped Cycle.
                revivalCancelledInterviews = await dbContext.Interviews
                    .Where(row => row.ApplicationId == existingApplication.Id
                        && row.Status == InterviewStatus.Scheduled)
                    .ToListAsync(cancellationToken);
                foreach (var interview in revivalCancelledInterviews)
                {
                    interview.Status = InterviewStatus.Cancelled;
                    interview.Revision++;
                }
            }
            else
            {
                application = new Application
                {
                    JobPostingId = job.Id,
                    ResumeId = resume.Id,
                    CandidateId = candidate.Data.Id,
                    CoverLetter = normalizedCoverLetter,
                    CurrentStatus = ApplicationStatus.Pending,
                    SnapshotSummary = resume.Summary,
                    SnapshotFileUrl = resume.FileUrl,
                    SnapshotJson = JsonSerializer.Serialize(snapshot),
                    JobSnapshotJson = jobSnapshotJson,
                    AppliedAt = now
                };
                dbContext.Applications.Add(application);
            }
            await dbContext.SaveChangesAsync(cancellationToken);

            if (isRevival)
            {
                // Scores key on (job, resume); drop rows for the old and the
                // revived resume so a stale score cannot survive the re-apply.
                await dbContext.MatchScores
                    .Where(score => score.JobPostingId == job.Id
                        && (score.ResumeId == resume.Id || score.ResumeId == previousResumeId))
                    .ExecuteDeleteAsync(cancellationToken);
            }

            history = new ApplicationStatusHistory
            {
                ApplicationId = application.Id,
                Status = ApplicationStatus.Pending,
                ChangedByUserId = candidate.Data.UserId,
                Notes = isRevival ? "Application resubmitted" : "Application submitted",
                ChangedAt = now
            };
            dbContext.ApplicationStatusHistories.Add(history);

            foreach (var employerUserId in employerUserIds)
            {
                var notification = new Notification
                {
                    UserId = employerUserId,
                    Title = notificationTitle,
                    Content = notificationContent,
                    Kind = NotificationKinds.ApplicationSubmitted,
                    RelatedJobPostingId = job.Id,
                    IsRead = false,
                    CreatedAt = now
                };
                addedNotifications.Add(notification);
                dbContext.Notifications.Add(notification);
            }

            await dbContext.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            committed = true;
        }
        catch (DbUpdateException exception)
        {
            // Resolve owned tracking before the duplicate-check query below.
            DetachOwnedRows();
            await transaction.RollbackAsync(cancellationToken);

            // ponytail: the unique (job, candidate) index is the hard guarantee; a racing
            // second request lands here and must read as a friendly conflict, not a 500.
            var duplicate = await dbContext.Applications
                .AsNoTracking()
                .AnyAsync(
                    row => row.JobPostingId == jobId && row.CandidateId == candidate.Data.Id
                        && row.CurrentStatus != ApplicationStatus.Withdrawn
                        && row.CurrentStatus != ApplicationStatus.Rejected,
                    cancellationToken);
            if (duplicate)
                return DuplicateApplication();

            logger.LogError(exception, "Apply to job {JobId} for candidate {CandidateId} failed.",
                jobId, candidate.Data.Id);
            throw;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await transaction.RollbackAsync(cancellationToken);
            logger.LogError(exception, "Apply to job {JobId} for candidate {CandidateId} failed.",
                jobId, candidate.Data.Id);
            throw;
        }
        finally
        {
            // Covers failure, duplicate conflict and cancellation; never a committed call.
            if (!committed)
                DetachOwnedRows();
        }

        // Post-commit only: rollback and cancellation paths above never reach here.
        if (broadcaster is not null)
        {
            foreach (var employerUserId in employerUserIds)
            {
                try
                {
                    await broadcaster.NotifyAsync(employerUserId, notificationTitle, cancellationToken);
                }
                catch (Exception exception)
                {
                    logger.LogWarning(exception, "Could not push an application notification; the saved change remains successful.");
                }
            }
        }

        logger.LogInformation("Candidate {CandidateId} applied to job {JobId} with resume {ResumeId}.",
            candidate.Data.Id, jobId, resumeId);
        return ServiceResult<ApplyResultDto>.Ok(
            new ApplyResultDto(application!.Id, application.CurrentStatus, application.AppliedAt));
    }

    public async Task<ServiceResult> WithdrawAsync(
        string? userId,
        int applicationId,
        CancellationToken cancellationToken = default)
    {
        var candidate = await ResolveCandidateAsync(userId, cancellationToken);
        if (!candidate.Success)
            return ServiceResult.Fail(candidate.ErrorType!.Value, candidate.Errors);

        var application = await dbContext.Applications.FirstOrDefaultAsync(
            row => row.Id == applicationId && row.CandidateId == candidate.Data.Id,
            cancellationToken);
        if (application is null)
            return ServiceResult.Fail(ServiceErrorType.NotFound, "Application not found.");

        // Offered is declinable: withdrawing it is the candidate's reply path.
        // Rejected/Withdrawn stay terminal.
        if (application.CurrentStatus is ApplicationStatus.Rejected
            or ApplicationStatus.Withdrawn)
        {
            return ServiceResult.Fail(
                ServiceErrorType.Conflict,
                $"An application that is {application.CurrentStatus} can no longer be withdrawn.");
        }

        var now = timeProvider.GetUtcNow().UtcDateTime;
        var jobInfo = await dbContext.JobPostings
            .AsNoTracking()
            .Where(row => row.Id == application.JobPostingId)
            .Select(row => new { row.CompanyProfileId, row.Title })
            .FirstOrDefaultAsync(cancellationToken);
        var employerUserIds = jobInfo is null
            ? new List<string>()
            : await hotjob.Services.Admin.CompanyMemberNotifier.ResolveCompanyRecipientIdsAsync(
                dbContext, jobInfo.CompanyProfileId, cancellationToken);
        var withdrawnTitle = NotificationText.Title("Application withdrawn");
        var withdrawnContent = NotificationText.Content(
            $"{candidate.Data.FullName} withdrew their application for \"{jobInfo?.Title}\".");
        var addedNotifications = new List<Notification>();
        var scheduledInterviews = new List<Interview>();
        ApplicationStatusHistory? history = null;
        var committed = false;
        var casSucceeded = false;
        var expectedStatus = application.CurrentStatus;
        var expectedAppliedAt = application.AppliedAt;

        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            // Compare-and-swap on the status read above: a concurrent employer
            // rejection (or a second withdrawal) that lands first wins, and this
            // attempt conflicts instead of overwriting the winning status or
            // writing a second Withdrawn history row. An Unchanged tracked
            // application is detached so a later SaveChanges cannot replay it;
            // a Modified one keeps its other pending edits, with only the
            // status property synced to the database value below.
            // AppliedAt is the cycle marker: a stale read from before a
            // withdraw+reapply cycle must not withdraw the unseen new cycle.
            var affected = await dbContext.Applications
                .Where(row => row.Id == application.Id
                    && row.CandidateId == candidate.Data.Id
                    && row.CurrentStatus == expectedStatus
                    && row.AppliedAt == expectedAppliedAt)
                .ExecuteUpdateAsync(
                    setters => setters.SetProperty(row => row.CurrentStatus, ApplicationStatus.Withdrawn),
                    cancellationToken);
            var applicationEntry = dbContext.Entry(application);
            if (affected == 0)
            {
                await transaction.RollbackAsync(cancellationToken);
                if (applicationEntry.State == EntityState.Modified)
                {
                    var databaseStatus = await dbContext.Applications.AsNoTracking()
                        .Where(row => row.Id == application.Id)
                        .Select(row => (ApplicationStatus?)row.CurrentStatus)
                        .FirstOrDefaultAsync(cancellationToken);
                    if (databaseStatus is null)
                        applicationEntry.State = EntityState.Detached;
                    else
                    {
                        var statusProperty = applicationEntry.Property(row => row.CurrentStatus);
                        statusProperty.OriginalValue = databaseStatus.Value;
                        statusProperty.CurrentValue = databaseStatus.Value;
                    }
                }
                else if (applicationEntry.State == EntityState.Unchanged)
                {
                    applicationEntry.State = EntityState.Detached;
                }

                return ServiceResult.Fail(
                    ServiceErrorType.Conflict,
                    $"Application changed from {expectedStatus} before the withdrawal.");
            }

            casSucceeded = true;
            if (applicationEntry.State == EntityState.Unchanged)
            {
                applicationEntry.State = EntityState.Detached;
            }
            else if (applicationEntry.State == EntityState.Modified)
            {
                var statusProperty = applicationEntry.Property(row => row.CurrentStatus);
                statusProperty.OriginalValue = ApplicationStatus.Withdrawn;
                statusProperty.CurrentValue = ApplicationStatus.Withdrawn;
            }

            // Tracked rows: this one transaction persists the withdrawal, its
            // history and the interview cancellations together. Completed and
            // already-Cancelled interviews are left untouched. Revision++ makes
            // an employer edit begun from the pre-withdrawal revision lose its
            // guarded update instead of rescheduling a cancelled interview.
            scheduledInterviews = await dbContext.Interviews
                .Where(row => row.ApplicationId == application.Id
                    && row.Status == InterviewStatus.Scheduled)
                .ToListAsync(cancellationToken);
            foreach (var interview in scheduledInterviews)
            {
                interview.Status = InterviewStatus.Cancelled;
                interview.Revision++;
            }

            history = new ApplicationStatusHistory
            {
                ApplicationId = application.Id,
                Status = ApplicationStatus.Withdrawn,
                ChangedByUserId = candidate.Data.UserId,
                Notes = "Withdrawn by candidate",
                ChangedAt = now
            };
            dbContext.ApplicationStatusHistories.Add(history);

            foreach (var employerUserId in employerUserIds)
            {
                var notification = new Notification
                {
                    UserId = employerUserId,
                    Title = withdrawnTitle,
                    Content = withdrawnContent,
                    Kind = NotificationKinds.ApplicationWithdrawn,
                    RelatedJobPostingId = application.JobPostingId,
                    IsRead = false,
                    CreatedAt = now
                };
                addedNotifications.Add(notification);
                dbContext.Notifications.Add(notification);
            }

            await dbContext.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            committed = true;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await transaction.RollbackAsync(cancellationToken);
            logger.LogError(exception,
                "Withdraw application {ApplicationId} for candidate {CandidateId} failed.",
                applicationId, candidate.Data.Id);
            throw;
        }
        finally
        {
            // Failure/cancellation rolls the transaction back (explicitly above
            // or by disposal). An Unchanged tracked application is detached so
            // a retry on the same scoped context re-reads the persisted state;
            // a Modified one keeps its pending edits, with the status property
            // reset to the pre-CAS value the rollback restored. Interviews
            // loaded by this call get only this call's Status/Revision edits
            // reverted (other pending edits on them survive); the history row
            // this call added is detached.
            if (!committed)
            {
                var applicationEntry = dbContext.Entry(application);
                if (applicationEntry.State == EntityState.Unchanged)
                {
                    applicationEntry.State = EntityState.Detached;
                }
                else if (applicationEntry.State == EntityState.Modified && casSucceeded)
                {
                    var statusProperty = applicationEntry.Property(row => row.CurrentStatus);
                    statusProperty.OriginalValue = expectedStatus;
                    statusProperty.CurrentValue = expectedStatus;
                }

                foreach (var interview in scheduledInterviews)
                {
                    var interviewEntry = dbContext.Entry(interview);
                    if (interviewEntry.State == EntityState.Detached)
                        continue;
                    interviewEntry.Property(row => row.Status).CurrentValue =
                        interviewEntry.Property(row => row.Status).OriginalValue;
                    interviewEntry.Property(row => row.Revision).CurrentValue =
                        interviewEntry.Property(row => row.Revision).OriginalValue;
                }

                if (history is not null)
                    dbContext.Entry(history).State = EntityState.Detached;

                foreach (var notification in addedNotifications)
                    if (dbContext.Entry(notification).State != EntityState.Detached)
                        dbContext.Entry(notification).State = EntityState.Detached;
            }
        }

        if (broadcaster is not null)
        {
            foreach (var employerUserId in employerUserIds)
            {
                try
                {
                    await broadcaster.NotifyAsync(employerUserId, withdrawnTitle, cancellationToken);
                }
                catch (Exception exception)
                {
                    logger.LogWarning(exception, "Could not push a withdrawal notification; the saved change remains successful.");
                }
            }
        }

        logger.LogInformation("Candidate {CandidateId} withdrew application {ApplicationId}.",
            candidate.Data.Id, applicationId);
        return ServiceResult.Ok();
    }

    private async Task<ServiceResult<(int Id, string UserId, string FullName)>> ResolveCandidateAsync(
        string? userId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(userId))
            return ServiceResult<(int, string, string)>.Fail(ServiceErrorType.Unauthorized, "Not signed in.");

        var candidate = await dbContext.Candidates
            .AsNoTracking()
            .Where(row => row.UserId == userId)
            .Select(row => new { row.Id, row.UserId, row.FullName, row.User.IsActive })
            .FirstOrDefaultAsync(cancellationToken);

        if (candidate is null)
            return ServiceResult<(int, string, string)>.Fail(ServiceErrorType.NotFound, "Candidate profile not found.");
        if (!candidate.IsActive)
            return ServiceResult<(int, string, string)>.Fail(ServiceErrorType.Unauthorized, "This account is inactive.");

        return ServiceResult<(int, string, string)>.Ok((candidate.Id, candidate.UserId, candidate.FullName));
    }

    private static ServiceResult<ApplyResultDto> DuplicateApplication() =>
        ServiceResult<ApplyResultDto>.Fail(
            ServiceErrorType.Conflict, "You have already applied to this job.");

    // Unspecified expiry ticks are a Vietnam picked date (midnight), not UTC:
    // they stay open through the end of that Vietnam day. Explicit UTC/local
    // instants keep their exact instant.
    private static DateTime EffectiveExpiry(DateTime expiry) =>
        expiry.Kind == DateTimeKind.Unspecified && expiry.TimeOfDay == TimeSpan.Zero
            ? VietnamTime.FromVietnam(expiry.Date.AddDays(1))
            : VietnamTime.NormalizeToUtc(expiry);

    // Candidate touch-lock first (same statement/order as erasure), then recheck:
    // a writer queued behind an erasure transaction sees the erased account here.
    private async Task<bool> LockCandidateAndRecheckAsync(
        int candidateId, string userId, CancellationToken cancellationToken)
    {
        await dbContext.Candidates
            .Where(row => row.Id == candidateId)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(row => row.FullName, row => row.FullName),
                cancellationToken);

        var account = await dbContext.Candidates
            .AsNoTracking()
            .Where(row => row.Id == candidateId && row.UserId == userId)
            .Select(row => new { row.User.IsActive, row.User.Email })
            .FirstOrDefaultAsync(cancellationToken);

        return account is { IsActive: true }
            && !AdminPrivacyService.IsAnonymizedEmail(account.Email);
    }
    private async Task LockCompanyRowAsync(int companyId, CancellationToken cancellationToken)
    {
        if ((dbContext.Database.ProviderName?.Contains("MySql", StringComparison.OrdinalIgnoreCase)) == true)
        {
            await dbContext.Database.SqlQueryRaw<int>(
                "SELECT Id FROM CompanyProfiles WHERE Id = @p0 FOR SHARE", companyId)
                .ToListAsync(cancellationToken);
            return;
        }

        await dbContext.CompanyProfiles
            .Where(row => row.Id == companyId)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(row => row.Status, row => row.Status),
                cancellationToken);
    }

    private async Task LockJobRowAsync(int jobId, CancellationToken cancellationToken)
    {
        if ((dbContext.Database.ProviderName?.Contains("MySql", StringComparison.OrdinalIgnoreCase)) == true)
        {
            await dbContext.Database.SqlQueryRaw<int>(
                "SELECT Id FROM JobPostings WHERE Id = @p0 FOR UPDATE", jobId)
                .ToListAsync(cancellationToken);
            return;
        }

        await dbContext.JobPostings
            .Where(row => row.Id == jobId)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(row => row.ExpiryDate, row => row.ExpiryDate),
                cancellationToken);
    }

    private async Task LockResumeRowAsync(int resumeId, int candidateId, CancellationToken cancellationToken)
    {
        if ((dbContext.Database.ProviderName?.Contains("MySql", StringComparison.OrdinalIgnoreCase)) == true)
        {
            await dbContext.Database.SqlQueryRaw<int>(
                "SELECT Id FROM Resumes WHERE Id = @p0 AND CandidateId = @p1 FOR UPDATE",
                resumeId, candidateId)
                .ToListAsync(cancellationToken);
            return;
        }

        await dbContext.Resumes
            .Where(row => row.Id == resumeId && row.CandidateId == candidateId)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(row => row.FileUrl, row => row.FileUrl),
                cancellationToken);
    }

    private static string? Normalize(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
