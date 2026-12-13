using System.Globalization;
using hotjob.Data;
using hotjob.DTOs.Admin;
using hotjob.Models.Admin;
using hotjob.Models.Application;
using hotjob.Models.Users;
using hotjob.Services.Candidate;
using hotjob.Services.Common;
using hotjob.Services.Job;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace hotjob.Services.Admin;

/// <summary>Erases a candidate's personal data on request while keeping the records others depend on.</summary>
public interface IAdminPrivacyService
{
    /// <summary>
    /// Irreversibly anonymizes a candidate account. Profile, CV content and files, cover letters,
    /// saved jobs, inbox and any pending or rejected company join request are removed, the name is
    /// taken out of employers' "new application" notices, and the account is disabled under a
    /// placeholder email. Open applications are withdrawn and scheduled interviews cancelled; the
    /// applications themselves (dates, history, interviews), reviews' ratings and payments stay so
    /// employers' pipelines, company ratings and accounting remain consistent. Active company
    /// members are refused. <paramref name="confirmEmail"/> must repeat the account's current email.
    /// </summary>
    Task<ServiceResult<AdminAnonymizeResultDto>> AnonymizeCandidateAsync(
        string userId, string reason, string confirmEmail, CancellationToken cancellationToken = default);
}

public sealed class AdminPrivacyService(
    ApplicationDbContext dbContext,
    IAdminAuditService auditService,
    ICvFileStorage cvFileStorage,
    ILogger<AdminPrivacyService> logger,
    TimeProvider? timeProvider = null) : IAdminPrivacyService
{
    public const string AnonymizedName = "Deleted user";
    public const string RemovedResumeTitle = "Removed resume";
    /// <summary>Erased accounts keep an email at this domain, which never receives mail.</summary>
    public const string AnonymizedDomain = "@deleted.invalid";
    private const string ScrubbedText = "[deleted user]";
    private const int MaxReasonLength = 300;

    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;

    public static bool IsAnonymizedEmail(string? email) =>
        email is not null && email.EndsWith(AnonymizedDomain, StringComparison.OrdinalIgnoreCase);

    public async Task<ServiceResult<AdminAnonymizeResultDto>> AnonymizeCandidateAsync(
        string userId,
        string reason,
        string confirmEmail,
        CancellationToken cancellationToken = default)
    {
        AdminWriteTransaction.EnsureNone(dbContext);
        var trimmedReason = reason?.Trim();
        if (string.IsNullOrEmpty(trimmedReason))
            return Fail(ServiceErrorType.Validation, "A reason is required (e.g. the candidate's request reference).");
        if (trimmedReason.Length > MaxReasonLength)
            return Fail(ServiceErrorType.Validation, $"The reason must be at most {MaxReasonLength} characters.");

        var actingAdminId = await auditService.GetRequiredAdminIdAsync();

        var user = await dbContext.Users.FirstOrDefaultAsync(row => row.Id == userId, cancellationToken);
        if (user is null)
            return Fail(ServiceErrorType.NotFound, "User not found.");
        if (user.Id == actingAdminId)
            return Fail(ServiceErrorType.Conflict, "You cannot erase your own account.");
        if (IsAnonymizedEmail(user.Email))
            return Fail(ServiceErrorType.Conflict, "This account's personal data has already been erased.");
        if (!string.Equals(user.Email?.Trim(), confirmEmail?.Trim(), StringComparison.OrdinalIgnoreCase))
            return Fail(ServiceErrorType.Validation, "Type the account's email exactly to confirm.");

        var roles = await dbContext.UserRoles
            .Where(userRole => userRole.UserId == userId)
            .Join(dbContext.Roles, userRole => userRole.RoleId, role => role.Id, (_, role) => role.Name)
            .ToListAsync(cancellationToken);
        if (roles.Contains(AppRoles.Admin))
            return Fail(ServiceErrorType.Conflict, "Administrator accounts cannot be erased here.");

        // A join request that was never approved holds only a name and position, so it goes with the
        // candidate. An active member's account is part of the company's own records and is refused.
        var joinRequest = await dbContext.Employers
            .Where(employer => employer.UserId == userId)
            .Select(employer => new { employer.Id, employer.FullName, employer.MembershipStatus, employer.Company.CompanyName })
            .FirstOrDefaultAsync(cancellationToken);
        if (joinRequest is { MembershipStatus: MembershipStatus.Active })
        {
            return Fail(
                ServiceErrorType.Conflict,
                $"This account is an active member of '{joinRequest.CompanyName}'. Only candidate accounts and pending or rejected join requests can be erased.");
        }

        var candidate = await dbContext.Candidates.FirstOrDefaultAsync(row => row.UserId == userId, cancellationToken);
        if (candidate is null)
            return Fail(ServiceErrorType.NotFound, "This account has no candidate profile.");

        var candidateId = candidate.Id;
        var oldEmail = user.Email ?? string.Empty;
        var formerName = candidate.FullName;
        var appliedJobs = await dbContext.Applications
            .Where(application => application.CandidateId == candidateId)
            .Select(application => new { application.JobPostingId, application.JobPosting.Title })
            .ToListAsync(cancellationToken);
        var resumes = await dbContext.Resumes
            .Where(resume => resume.CandidateId == candidateId)
            .Select(resume => new { resume.Id, resume.FileUrl, Referenced = resume.Applications.Any() })
            .ToListAsync(cancellationToken);
        var snapshotFiles = await dbContext.Applications
            .Where(application => application.CandidateId == candidateId && application.SnapshotFileUrl != null)
            .Select(application => application.SnapshotFileUrl!)
            .ToListAsync(cancellationToken);
        var files = resumes.Select(resume => resume.FileUrl)
            .Concat(snapshotFiles)
            .Where(url => !string.IsNullOrWhiteSpace(url))
            .Select(url => url!)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var becameActiveMember = false;
        var applicationsScrubbed = 0;
        var applicationsWithdrawn = 0;
        var interviewsCancelled = 0;
        try
        {
        await AdminWriteTransaction.RunAsync(dbContext, async () =>
        {
            var now = clock.GetUtcNow().UtcDateTime;

            // CV content. Resumes an application points at must stay (FK Restrict) but are emptied.
            await dbContext.Educations.Where(row => row.Resume.CandidateId == candidateId).ExecuteDeleteAsync(cancellationToken);
            await dbContext.WorkExperiences.Where(row => row.Resume.CandidateId == candidateId).ExecuteDeleteAsync(cancellationToken);
            await dbContext.ResumeSkills.Where(row => row.Resume.CandidateId == candidateId).ExecuteDeleteAsync(cancellationToken);
            await dbContext.MatchScores.Where(row => row.Resume.CandidateId == candidateId).ExecuteDeleteAsync(cancellationToken);
            await dbContext.Resumes
                .Where(resume => resume.CandidateId == candidateId && !resume.Applications.Any())
                .ExecuteDeleteAsync(cancellationToken);
            await dbContext.Resumes
                .Where(resume => resume.CandidateId == candidateId)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(resume => resume.Title, RemovedResumeTitle)
                    .SetProperty(resume => resume.Summary, (string?)null)
                    .SetProperty(resume => resume.FileUrl, (string?)null)
                    .SetProperty(resume => resume.IsPrimary, false), cancellationToken);

            // Applications keep dates, history and interviews; the frozen CV and letter go.
            applicationsScrubbed = await dbContext.Applications
                .Where(application => application.CandidateId == candidateId)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(application => application.CoverLetter, (string?)null)
                    .SetProperty(application => application.SnapshotJson, (string?)null)
                    .SetProperty(application => application.SnapshotSummary, (string?)null)
                    .SetProperty(application => application.SnapshotFileUrl, (string?)null), cancellationToken);

            // Nobody is left to interview: open applications are withdrawn (Offered/closed ones keep their
            // outcome) and scheduled interviews cancelled, so employers stop working on this candidate.
            var openStatuses = JobClosure.OpenStatuses.ToList();
            var openApplications = await dbContext.Applications
                .Where(application => application.CandidateId == candidateId && openStatuses.Contains(application.CurrentStatus))
                .ToListAsync(cancellationToken);
            foreach (var application in openApplications)
            {
                application.CurrentStatus = ApplicationStatus.Withdrawn;
                dbContext.ApplicationStatusHistories.Add(new ApplicationStatusHistory
                {
                    ApplicationId = application.Id,
                    Status = ApplicationStatus.Withdrawn,
                    ChangedByUserId = actingAdminId,
                    Notes = ApplicationHistoryNotes.CandidateDataErased,
                    ChangedAt = now
                });
            }

            applicationsWithdrawn = openApplications.Count;
            interviewsCancelled = await dbContext.Interviews
                .Where(interview => interview.Application.CandidateId == candidateId && interview.Status == InterviewStatus.Scheduled)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(interview => interview.Status, InterviewStatus.Cancelled)
                    // Same automatic-cancellation rule as every other path: advance
                    // the revision so a stale employer edit cannot reschedule it.
                    .SetProperty(interview => interview.Revision, interview => interview.Revision + 1), cancellationToken);

            // Employers were told "<name> applied for ..."; keep the notice, drop the name and resume title.
            foreach (var job in appliedJobs.DistinctBy(job => job.JobPostingId))
            {
                var jobId = job.JobPostingId;
                var noticeTitle = $"New application for {job.Title}";
                var namedPrefix = $"{formerName} applied for \"{job.Title}\"";
                var neutral = $"A candidate applied for \"{job.Title}\". Their personal data has since been erased.";
                await dbContext.Notifications
                    .Where(notification => notification.Title == noticeTitle
                        && notification.Content != null
                        && notification.Content.StartsWith(namedPrefix)
                        && (notification.RelatedJobPostingId == null || notification.RelatedJobPostingId == jobId))
                    .ExecuteUpdateAsync(setters => setters.SetProperty(notification => notification.Content, neutral), cancellationToken);
            }

            if (joinRequest is not null)
            {
                // The admin's decision on the request stays in the audit log, without the name.
                var employerTarget = joinRequest.Id.ToString(CultureInfo.InvariantCulture);
                var requestLogs = await dbContext.AdminAuditLogs
                    .Where(log => log.TargetType == AuditTargetTypes.Employer && log.TargetId == employerTarget && log.Detail != null)
                    .ToListAsync(cancellationToken);
                if (joinRequest.FullName.Length > 0)
                {
                    foreach (var log in requestLogs)
                    {
                        log.Detail = log.Detail!.Replace(joinRequest.FullName, ScrubbedText, StringComparison.OrdinalIgnoreCase);
                    }
                }

                var deletedEmployer = await dbContext.Employers
                    .Where(employer => employer.Id == joinRequest.Id && employer.MembershipStatus != MembershipStatus.Active)
                    .ExecuteDeleteAsync(cancellationToken);
                if (deletedEmployer == 0)
                {
                    // Approved after the snapshot: roll the whole erasure back.
                    becameActiveMember = true;
                    throw new DbUpdateConcurrencyException("Employer became an active member concurrently.");
                }
                await dbContext.UserRoles
                    .Where(userRole => userRole.UserId == userId
                        && dbContext.Roles.Any(role => role.Id == userRole.RoleId && role.Name == AppRoles.Employer))
                    .ExecuteDeleteAsync(cancellationToken);
            }

            await dbContext.SavedJobs.Where(row => row.CandidateId == candidateId).ExecuteDeleteAsync(cancellationToken);
            await dbContext.Notifications.Where(row => row.UserId == userId).ExecuteDeleteAsync(cancellationToken);
            await dbContext.UserLogins.Where(row => row.UserId == userId).ExecuteDeleteAsync(cancellationToken);
            await dbContext.UserTokens.Where(row => row.UserId == userId).ExecuteDeleteAsync(cancellationToken);
            await dbContext.RefreshTokens
                .Where(token => token.UserId == userId && token.RevokedAtUtc == null)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(token => token.RevokedAtUtc, now)
                    .SetProperty(token => token.RevokedReason, "AccountErased"), cancellationToken);

            candidate.FullName = AnonymizedName;
            candidate.DateOfBirth = null;
            candidate.Gender = null;
            candidate.Address = null;
            candidate.AvatarUrl = null;
            candidate.GithubUrl = null;
            candidate.LinkedInUrl = null;
            candidate.Position = null;
            candidate.Summary = null;
            candidate.JobSeekingStatus = null;
            candidate.PreferredWorkModel = null;
            candidate.PreferredLocation = null;
            candidate.IsDiscoverable = false;
            candidate.BoostUntil = null;

            var placeholder = $"deleted-{user.Id}{AnonymizedDomain}";
            user.Email = placeholder;
            user.NormalizedEmail = placeholder.ToUpperInvariant();
            user.UserName = placeholder;
            user.NormalizedUserName = placeholder.ToUpperInvariant();
            user.EmailConfirmed = false;
            user.PhoneNumber = null;
            user.PhoneNumberConfirmed = false;
            user.PasswordHash = null;
            user.SecurityStamp = Guid.NewGuid().ToString("N");
            user.ConcurrencyStamp = Guid.NewGuid().ToString("N");
            user.IsActive = false;

            // Earlier audit entries quote the email or name; keep the entries, drop the PII.
            if (oldEmail.Length > 0)
            {
                var quoting = await dbContext.AdminAuditLogs
                    .Where(log => log.Detail != null && log.Detail.Contains(oldEmail))
                    .ToListAsync(cancellationToken);
                if (formerName.Length > 0)
                {
                    quoting.AddRange(await dbContext.AdminAuditLogs
                        .Where(log => log.Detail != null && log.Detail.Contains(formerName))
                        .ToListAsync(cancellationToken));
                }
                foreach (var log in quoting.DistinctBy(log => log.Id))
                {
                    log.Detail = log.Detail!.Replace(oldEmail, ScrubbedText, StringComparison.OrdinalIgnoreCase);
                    if (formerName.Length > 0)
                        log.Detail = log.Detail.Replace(formerName, ScrubbedText, StringComparison.OrdinalIgnoreCase);
                }
                var adminEmailLogs = await dbContext.AdminAuditLogs
                    .Where(log => log.AdminEmail == oldEmail)
                    .ToListAsync(cancellationToken);
                foreach (var log in adminEmailLogs)
                {
                    log.AdminEmail = ScrubbedText;
                }
            }

            await dbContext.SaveChangesAsync(cancellationToken);

            var scrubbedReason = trimmedReason;
            if (oldEmail.Length > 0)
                scrubbedReason = scrubbedReason.Replace(oldEmail, ScrubbedText, StringComparison.OrdinalIgnoreCase);
            if (formerName.Length > 0)
                scrubbedReason = scrubbedReason.Replace(formerName, ScrubbedText, StringComparison.OrdinalIgnoreCase);

            await auditService.LogAsync(
                AuditActions.UserAnonymize,
                AuditTargetTypes.User,
                userId,
                string.Create(CultureInfo.InvariantCulture,
                    $"Erased candidate personal data ({resumes.Count} resume(s), {applicationsScrubbed} application(s) scrubbed, {applicationsWithdrawn} withdrawn, {interviewsCancelled} interview(s) cancelled): {scrubbedReason}"));
        }, cancellationToken);
        }
        catch (DbUpdateConcurrencyException) when (becameActiveMember)
        {
            return Fail(ServiceErrorType.Conflict, "This account became an active member of a company, so it cannot be erased here.");
        }

        // Files go only after the database commit, so a rollback never leaves rows pointing at deleted files.
        var filesDeleted = 0;
        var filesFailed = 0;
        foreach (var file in files)
        {
            bool deleted;
            try
            {
                deleted = await cvFileStorage.DeleteAsync(file, cancellationToken);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(exception, "Could not delete CV file {File} while erasing user {UserId}.", file, userId);
                deleted = false;
            }
            if (deleted)
                filesDeleted++;
            else
                filesFailed++;
        }

        logger.LogInformation("Admin {AdminId} erased the personal data of user {UserId}.", actingAdminId, userId);
        return ServiceResult<AdminAnonymizeResultDto>.Ok(new AdminAnonymizeResultDto(
            ResumesDeleted: resumes.Count(resume => !resume.Referenced),
            ResumesScrubbed: resumes.Count(resume => resume.Referenced),
            ApplicationsScrubbed: applicationsScrubbed,
            FilesDeleted: filesDeleted,
            ApplicationsWithdrawn: applicationsWithdrawn,
            InterviewsCancelled: interviewsCancelled,
            FilesFailed: filesFailed));
    }

    private static ServiceResult<AdminAnonymizeResultDto> Fail(ServiceErrorType type, string error) =>
        ServiceResult<AdminAnonymizeResultDto>.Fail(type, error);
}
