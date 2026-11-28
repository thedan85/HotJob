using System.Globalization;
using hotjob.Data;
using hotjob.DTOs.Admin;
using hotjob.Models.Admin;
using hotjob.Services.Candidate;
using hotjob.Services.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace hotjob.Services.Admin;

/// <summary>Erases a candidate's personal data on request while keeping the records others depend on.</summary>
public interface IAdminPrivacyService
{
    /// <summary>
    /// Irreversibly anonymizes a candidate account. Profile, CV content and files, cover letters,
    /// saved jobs and inbox are removed; the account is disabled under a placeholder email.
    /// Applications (status, dates, history, interviews), reviews' ratings and payments stay so
    /// employers' pipelines, company ratings and accounting remain consistent.
    /// <paramref name="confirmEmail"/> must repeat the account's current email.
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
    private const string AnonymizedDomain = "@deleted.invalid";
    private const string ScrubbedEmail = "[deleted user]";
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
        if (await dbContext.Employers.AnyAsync(employer => employer.UserId == userId, cancellationToken))
            return Fail(ServiceErrorType.Conflict, "This account is also an employer member. Remove its company membership first.");

        var candidate = await dbContext.Candidates.FirstOrDefaultAsync(row => row.UserId == userId, cancellationToken);
        if (candidate is null)
            return Fail(ServiceErrorType.NotFound, "This account has no candidate profile.");

        var candidateId = candidate.Id;
        var oldEmail = user.Email ?? string.Empty;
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

        var applicationsScrubbed = 0;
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

            // Applications keep status, dates, history and interviews; the frozen CV and letter go.
            applicationsScrubbed = await dbContext.Applications
                .Where(application => application.CandidateId == candidateId)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(application => application.CoverLetter, (string?)null)
                    .SetProperty(application => application.SnapshotJson, (string?)null)
                    .SetProperty(application => application.SnapshotSummary, (string?)null)
                    .SetProperty(application => application.SnapshotFileUrl, (string?)null), cancellationToken);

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

            // Earlier audit entries quote the email; keep the entries, drop the address.
            if (oldEmail.Length > 0)
            {
                var quoting = await dbContext.AdminAuditLogs
                    .Where(log => log.Detail != null && log.Detail.Contains(oldEmail))
                    .ToListAsync(cancellationToken);
                foreach (var log in quoting)
                {
                    log.Detail = log.Detail!.Replace(oldEmail, ScrubbedEmail, StringComparison.OrdinalIgnoreCase);
                }
            }

            await dbContext.SaveChangesAsync(cancellationToken);

            await auditService.LogAsync(
                AuditActions.UserAnonymize,
                AuditTargetTypes.User,
                userId,
                string.Create(CultureInfo.InvariantCulture,
                    $"Erased candidate personal data ({resumes.Count} resume(s), {applicationsScrubbed} application(s) scrubbed): {trimmedReason}"));
        }, cancellationToken);

        // Files go only after the database commit, so a rollback never leaves rows pointing at deleted files.
        var filesDeleted = 0;
        foreach (var file in files)
        {
            try
            {
                await cvFileStorage.DeleteAsync(file, cancellationToken);
                filesDeleted++;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(exception, "Could not delete CV file {File} while erasing user {UserId}.", file, userId);
            }
        }

        logger.LogInformation("Admin {AdminId} erased the personal data of user {UserId}.", actingAdminId, userId);
        return ServiceResult<AdminAnonymizeResultDto>.Ok(new AdminAnonymizeResultDto(
            ResumesDeleted: resumes.Count(resume => !resume.Referenced),
            ResumesScrubbed: resumes.Count(resume => resume.Referenced),
            ApplicationsScrubbed: applicationsScrubbed,
            FilesDeleted: filesDeleted));
    }

    private static ServiceResult<AdminAnonymizeResultDto> Fail(ServiceErrorType type, string error) =>
        ServiceResult<AdminAnonymizeResultDto>.Fail(type, error);
}
