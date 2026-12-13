using System.Text.Json;
using hotjob.Data;
using hotjob.DTOs.Admin;
using hotjob.DTOs.Common;
using hotjob.Models.Admin;
using hotjob.Models.Application;
using hotjob.Services.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace hotjob.Services.Admin;

/// <summary>Read-only access to applications for settling disputes between candidates and employers.</summary>
public interface IAdminApplicationService
{
    Task<ServiceResult<PagedResponse<AdminApplicationListItemDto>>> ListAsync(
        AdminApplicationQuery query, CancellationToken cancellationToken = default);

    /// <summary>The frozen CV, cover letter, full status history, interviews and the candidate's related messages.</summary>
    Task<ServiceResult<AdminApplicationDetailDto>> GetDetailAsync(
        int applicationId, CancellationToken cancellationToken = default);
}

public sealed class AdminApplicationService(
    ApplicationDbContext dbContext,
    IAdminAuditService? auditService = null,
    ILogger<AdminApplicationService>? logger = null) : IAdminApplicationService
{

    public async Task<ServiceResult<PagedResponse<AdminApplicationListItemDto>>> ListAsync(
        AdminApplicationQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var page = Math.Max(query.Page, 1);
        var pageSize = Math.Clamp(query.PageSize, 1, 100);

        var applications = dbContext.Applications.AsNoTracking();
        if (query.Status is { } status)
            applications = applications.Where(application => application.CurrentStatus == status);
        if (query.CompanyId is { } companyId)
            applications = applications.Where(application => application.JobPosting.CompanyProfileId == companyId);
        if (query.JobId is { } jobId)
            applications = applications.Where(application => application.JobPostingId == jobId);
        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var pattern = SqlLike.Contains(query.Search.Trim());
            applications = applications.Where(application =>
                EF.Functions.Like(application.Candidate.FullName, pattern, SqlLike.EscapeCharacter)
                || EF.Functions.Like(application.Candidate.User.Email!, pattern, SqlLike.EscapeCharacter)
                || EF.Functions.Like(application.JobPosting.Title, pattern, SqlLike.EscapeCharacter)
                || EF.Functions.Like(application.JobPosting.Company.CompanyName, pattern, SqlLike.EscapeCharacter));
        }

        var total = await applications.CountAsync(cancellationToken);
        var items = await applications
            .OrderByDescending(application => application.AppliedAt)
            .ThenByDescending(application => application.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(application => new AdminApplicationListItemDto(
                application.Id,
                application.AppliedAt,
                application.CurrentStatus.ToString(),
                application.JobPostingId,
                application.JobPosting.Title,
                application.JobPosting.CompanyProfileId,
                application.JobPosting.Company.CompanyName,
                application.Candidate.UserId,
                application.Candidate.FullName,
                application.Candidate.User.Email ?? string.Empty))
            .ToListAsync(cancellationToken);

        return ServiceResult<PagedResponse<AdminApplicationListItemDto>>.Ok(new PagedResponse<AdminApplicationListItemDto>
        {
            Items = items,
            TotalCount = total,
            Page = page,
            PageSize = pageSize
        });
    }

    public async Task<ServiceResult<AdminApplicationDetailDto>> GetDetailAsync(
        int applicationId,
        CancellationToken cancellationToken = default)
    {
        var application = await dbContext.Applications
            .AsNoTracking()
            .Include(row => row.JobPosting).ThenInclude(job => job.Company)
            .Include(row => row.Candidate).ThenInclude(candidate => candidate.User)
            .Include(row => row.StatusHistory).ThenInclude(history => history.ChangedBy)
            .Include(row => row.Interviews)
            .AsSplitQuery()
            .FirstOrDefaultAsync(row => row.Id == applicationId, cancellationToken);
        if (application is null)
            return ServiceResult<AdminApplicationDetailDto>.Fail(ServiceErrorType.NotFound, "Application not found.");

        var job = application.JobPosting;
        var candidateUserId = application.Candidate.UserId;
        // Employer status/interview messages carry the job title rather than a job id, so match on both.
        var quotedTitle = $"\"{job.Title}\"";
        var messages = await dbContext.Notifications
            .AsNoTracking()
            .Where(notification => notification.UserId == candidateUserId
                && notification.CreatedAt >= application.AppliedAt
                && (notification.RelatedJobPostingId == job.Id
                    || (notification.RelatedJobPostingId == null && notification.Content != null && notification.Content.Contains(quotedTitle))))
            .OrderBy(notification => notification.CreatedAt)
            .ThenBy(notification => notification.Id)
            .Select(notification => new AdminApplicationMessageDto(
                notification.CreatedAt, notification.Title, notification.Content, notification.IsRead))
            .ToListAsync(cancellationToken);

        // Audit is best effort: a missing admin identity must never block the dispute read.
        if (auditService is not null)
        {
            try
            {
                await auditService.LogAsync(
                    AuditActions.ApplicationView,
                    AuditTargetTypes.Application,
                    application.Id.ToString(),
                    $"Viewed application for '{job.Title}' at '{job.Company.CompanyName}'.");
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // A failed save leaves the audit row tracked as Added on this long-lived circuit scope.
                foreach (var entry in dbContext.ChangeTracker.Entries<AdminAuditLog>()
                             .Where(entry => entry.State == EntityState.Added)
                             .ToList())
                {
                    entry.State = EntityState.Detached;
                }

                logger?.LogWarning(
                    exception,
                    "Could not write the application-view audit entry for application {ApplicationId}.",
                    application.Id);
            }
        }

        var email = application.Candidate.User?.Email ?? string.Empty;
        return ServiceResult<AdminApplicationDetailDto>.Ok(new AdminApplicationDetailDto(
            application.Id,
            application.AppliedAt,
            application.CurrentStatus.ToString(),
            application.CoverLetter,
            job.Id,
            job.Title,
            job.Status.ToString(),
            job.ModerationReason,
            job.CompanyProfileId,
            job.Company.CompanyName,
            candidateUserId,
            application.Candidate.FullName,
            email,
            AdminPrivacyService.IsAnonymizedEmail(email),
            DeserializeSnapshot(application.SnapshotJson),
            application.SnapshotSummary,
            application.SnapshotFileUrl,
            application.StatusHistory
                .OrderBy(history => history.ChangedAt)
                .ThenBy(history => history.Id)
                .Select(history => new AdminApplicationHistoryDto(
                    history.ChangedAt,
                    history.Status.ToString(),
                    history.ChangedBy?.Email,
                    history.Notes))
                .ToList(),
            application.Interviews
                .OrderBy(interview => interview.InterviewDate)
                .Select(interview => new AdminApplicationInterviewDto(
                    interview.InterviewDate,
                    interview.InterviewType?.ToString(),
                    interview.LocationOrLink,
                    interview.Status.ToString(),
                    interview.Notes))
                .ToList(),
            messages));
    }

    private static ResumeSnapshot? DeserializeSnapshot(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;
        try
        {
            return JsonSerializer.Deserialize<ResumeSnapshot>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
