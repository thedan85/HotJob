using System.Text.Json;
using hotjob.Data;
using hotjob.DTOs.Candidate;
using hotjob.Models;
using hotjob.Models.Application;
using hotjob.Models.Job;
using hotjob.Models.Users;
using hotjob.Services.Common;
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

        return ServiceResult<ApplyContextDto>.Ok(new ApplyContextDto
        {
            AlreadyApplied = application is not null,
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
        if (job.ExpiryDate is { } expiry && expiry <= now)
        {
            return ServiceResult<ApplyResultDto>.Fail(
                ServiceErrorType.Conflict, "This job is no longer accepting applications.");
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

        var alreadyApplied = await dbContext.Applications
            .AsNoTracking()
            .AnyAsync(
                row => row.JobPostingId == jobId && row.CandidateId == candidate.Data.Id,
                cancellationToken);
        if (alreadyApplied)
            return DuplicateApplication();

        // Resolve the audience server-side and dedupe by ordinal user id. Inactive
        // employers and disabled accounts are excluded from generated messages.
        var employerUserIds = (await dbContext.Employers
            .AsNoTracking()
            .Where(employer => employer.CompanyProfileId == job.CompanyProfileId
                && employer.MembershipStatus == MembershipStatus.Active
                && employer.IsActive
                && dbContext.Users.Any(user => user.Id == employer.UserId && user.IsActive))
            .Select(employer => employer.UserId)
            .ToListAsync(cancellationToken))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var notificationTitle = NotificationText.Title($"New application for {job.Title}");
        var notificationContent = NotificationText.Content(
            $"{candidate.Data.FullName} applied for \"{job.Title}\" with the resume \"{resume.Title}\".");

        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        Application? application = null;
        ApplicationStatusHistory? history = null;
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
        }

        try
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
                AppliedAt = now
            };
            dbContext.Applications.Add(application);
            await dbContext.SaveChangesAsync(cancellationToken);

            history = new ApplicationStatusHistory
            {
                ApplicationId = application.Id,
                Status = ApplicationStatus.Pending,
                ChangedByUserId = candidate.Data.UserId,
                Notes = "Application submitted",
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
                    row => row.JobPostingId == jobId && row.CandidateId == candidate.Data.Id,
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
                await broadcaster.NotifyAsync(employerUserId, notificationTitle, cancellationToken);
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

        if (application.CurrentStatus is ApplicationStatus.Offered
            or ApplicationStatus.Rejected
            or ApplicationStatus.Withdrawn)
        {
            return ServiceResult.Fail(
                ServiceErrorType.Conflict,
                $"An application that is {application.CurrentStatus} can no longer be withdrawn.");
        }

        var now = timeProvider.GetUtcNow().UtcDateTime;
        application.CurrentStatus = ApplicationStatus.Withdrawn;
        var scheduledInterviews = await dbContext.Interviews
            .Where(row => row.ApplicationId == application.Id && row.Status == InterviewStatus.Scheduled)
            .ToListAsync(cancellationToken);
        foreach (var interview in scheduledInterviews)
            interview.Status = InterviewStatus.Cancelled;
        dbContext.ApplicationStatusHistories.Add(new ApplicationStatusHistory
        {
            ApplicationId = application.Id,
            Status = ApplicationStatus.Withdrawn,
            ChangedByUserId = candidate.Data.UserId,
            Notes = "Withdrawn by candidate",
            ChangedAt = now
        });
        await dbContext.SaveChangesAsync(cancellationToken);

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
            .Select(row => new { row.Id, row.UserId, row.FullName })
            .FirstOrDefaultAsync(cancellationToken);

        return candidate is null
            ? ServiceResult<(int, string, string)>.Fail(ServiceErrorType.NotFound, "Candidate profile not found.")
            : ServiceResult<(int, string, string)>.Ok((candidate.Id, candidate.UserId, candidate.FullName));
    }

    private static ServiceResult<ApplyResultDto> DuplicateApplication() =>
        ServiceResult<ApplyResultDto>.Fail(
            ServiceErrorType.Conflict, "You have already applied to this job.");

    private static string? Normalize(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
