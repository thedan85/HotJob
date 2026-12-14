using hotjob.Data;
using hotjob.DTOs.Admin;
using hotjob.DTOs.Common;
using hotjob.Models;
using hotjob.Models.Admin;
using hotjob.Models.Application;
using hotjob.Models.Job;
using hotjob.Models.Users;
using hotjob.Services.Common;
using hotjob.Services.Job;
using hotjob.Services.Notifications;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace hotjob.Services.Admin;

public sealed class JobAdminService(
    ApplicationDbContext dbContext,
    IAdminAuditService auditService,
    ILogger<JobAdminService> logger,
    TimeProvider? timeProvider = null,
    INotificationBroadcaster? broadcaster = null) : IJobAdminService
{
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;

    private const int MaxReasonLength = 500;

    public Task<ServiceResult<PagedResponse<JobListItemDto>>> ListAsync(
        int page = 1,
        int pageSize = 20,
        string? search = null,
        JobStatus? status = null,
        CancellationToken cancellationToken = default) =>
        ListAsync(new AdminJobQuery { Page = page, PageSize = pageSize, Search = search, Status = status }, cancellationToken);

    public async Task<ServiceResult<PagedResponse<JobListItemDto>>> ListAsync(
        AdminJobQuery filter,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var page = Math.Max(filter.Page, 1);
        var pageSize = Math.Clamp(filter.PageSize, 1, 100);
        var search = filter.Search;
        var status = filter.Status;

        var query = dbContext.JobPostings.AsNoTracking();

        if (filter.CompanyId is { } companyId)
        {
            query = query.Where(j => j.CompanyProfileId == companyId);
        }

        if (filter.IsFeatured is { } featured)
        {
            var now = clock.GetUtcNow().UtcDateTime;
            query = featured
                ? query.Where(j => j.FeaturedUntil != null && j.FeaturedUntil > now)
                : query.Where(j => j.FeaturedUntil == null || j.FeaturedUntil <= now);
        }

        if (filter.IsModerated is { } moderated)
        {
            query = moderated
                ? query.Where(j => j.ModeratedAt != null)
                : query.Where(j => j.ModeratedAt == null);
        }

        if (status.HasValue)
        {
            query = query.Where(j => j.Status == status.Value);
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = SqlLike.Contains(search.Trim());
            query = query.Where(j =>
                EF.Functions.Like(j.Title, term, SqlLike.EscapeCharacter) ||
                EF.Functions.Like(j.Company.CompanyName, term, SqlLike.EscapeCharacter));
        }

        var ordered = status == JobStatus.PendingApproval
            // Review queue: oldest submission first, so nothing waits indefinitely.
            ? query.OrderBy(j => j.SubmittedForApprovalAt ?? j.CreatedAt).ThenBy(j => j.Id)
            : query.OrderByDescending(j => j.CreatedAt).ThenByDescending(j => j.Id);

        var total = await query.CountAsync(cancellationToken);
        var items = await ordered
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(j => new JobListItemDto(
                j.Id,
                j.Title,
                j.Company.CompanyName,
                j.Status.ToString(),
                j.Company.Location,
                j.ExpiryDate,
                j.CreatedAt,
                j.SubmittedForApprovalAt,
                j.Applications.Count,
                j.ModeratedAt,
                j.ModerationReason,
                j.CompanyProfileId,
                j.FeaturedUntil,
                j.Company.IsActive && j.Company.Status == CompanyStatus.Approved))
            .ToListAsync(cancellationToken);

        return ServiceResult<PagedResponse<JobListItemDto>>.Ok(new PagedResponse<JobListItemDto>
        {
            Items = items,
            TotalCount = total,
            Page = page,
            PageSize = pageSize
        });
    }

    public Task<ServiceResult<PagedResponse<JobListItemDto>>> ListPendingAsync(
        int page = 1,
        int pageSize = 20,
        string? search = null,
        CancellationToken cancellationToken = default) =>
        ListAsync(page, pageSize, search, JobStatus.PendingApproval, cancellationToken);

    public async Task<ServiceResult<JobDetailDto>> GetDetailAsync(
        int jobId,
        CancellationToken cancellationToken = default)
    {
        var job = await dbContext.JobPostings
            .AsNoTracking()
            .Include(j => j.Company)
            .FirstOrDefaultAsync(j => j.Id == jobId, cancellationToken);

        if (job is null)
            return ServiceResult<JobDetailDto>.Fail(ServiceErrorType.NotFound, "Job posting not found.");

        // ReviewedAt holds the latest decision; expose it under the matching outcome only.
        return ServiceResult<JobDetailDto>.Ok(new JobDetailDto(
            job.Id,
            job.Title,
            job.Description,
            job.Company.CompanyName,
            job.CompanyProfileId,
            job.Status.ToString(),
            job.Company.Location,
            job.CreatedAt,
            job.ExpiryDate,
            job.SubmittedForApprovalAt,
            job.Status is JobStatus.Approved or JobStatus.Published ? job.ReviewedAt : null,
            job.Status == JobStatus.Rejected ? job.ReviewedAt : null,
            job.RejectionReason,
            job.ReviewedByAdminId,
            job.ModeratedAt,
            job.ModerationReason));
    }

    public async Task<ServiceResult> ApproveAsync(
        int jobId,
        string adminUserId,
        CancellationToken cancellationToken = default)
    {
        AdminWriteTransaction.EnsureNone(dbContext);
        var job = await FindAsync(jobId, cancellationToken);
        if (job is null)
            return ServiceResult.Fail(ServiceErrorType.NotFound, "Job posting not found.");
        if (job.Status != JobStatus.PendingApproval)
            return ServiceResult.Fail(ServiceErrorType.Conflict, $"Only jobs pending approval can be approved (current status: {job.Status}).");

        var recipients = new List<string>();
        var lostRace = false;
        try
        {
        await AdminWriteTransaction.RunAsync(dbContext, async () =>
        {
            var now = clock.GetUtcNow().UtcDateTime;
            var affected = await dbContext.JobPostings
                .Where(row => row.Id == jobId && row.Status == JobStatus.PendingApproval)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(row => row.Status, JobStatus.Approved)
                    .SetProperty(row => row.ReviewedAt, now)
                    .SetProperty(row => row.ReviewedByAdminId, adminUserId)
                    .SetProperty(row => row.RejectionReason, (string?)null),
                    cancellationToken);
            if (affected == 0)
            {
                lostRace = true;
                throw new DbUpdateConcurrencyException("Job changed concurrently.");
            }
            await ReloadTrackedJobAsync(jobId, cancellationToken);
            // Approval does not publish: tell the employers so the job does not sit idle.
            recipients = (await CompanyMemberNotifier.StageForActiveMembersWithRecipientsAsync(
                dbContext,
                job.CompanyProfileId,
                NotificationKinds.JobReview,
                "Job approved",
                $"\"{job.Title}\" was approved. Publish it from My jobs to show it to candidates.",
                job.Id,
                now,
                cancellationToken)).Recipients;
            await dbContext.SaveChangesAsync(cancellationToken);

            await auditService.LogAsync(
                AuditActions.JobApprove,
                AuditTargetTypes.Job,
                job.Id.ToString(),
                $"Approved job '{job.Title}' at '{job.Company.CompanyName}'.");
        }, cancellationToken);
        }
        catch (DbUpdateConcurrencyException) when (lostRace)
        {
            return ServiceResult.Fail(ServiceErrorType.Conflict, "This job was already decided by someone else.");
        }
        await NotifyRecipientsAsync(recipients, "Job approved", cancellationToken);

        logger.LogInformation("Admin {AdminId} approved job posting {JobId}.", adminUserId, jobId);
        return ServiceResult.Ok();
    }

    public async Task<ServiceResult> RejectAsync(
        int jobId,
        string adminUserId,
        string reason,
        CancellationToken cancellationToken = default)
    {
        AdminWriteTransaction.EnsureNone(dbContext);
        var trimmed = reason?.Trim();
        if (string.IsNullOrEmpty(trimmed))
            return ServiceResult.Fail(ServiceErrorType.Validation, "A rejection reason is required.");
        if (trimmed.Length > MaxReasonLength)
            return ServiceResult.Fail(ServiceErrorType.Validation, $"The reason must be at most {MaxReasonLength} characters.");

        var job = await FindAsync(jobId, cancellationToken);
        if (job is null)
            return ServiceResult.Fail(ServiceErrorType.NotFound, "Job posting not found.");
        if (job.Status != JobStatus.PendingApproval)
            return ServiceResult.Fail(ServiceErrorType.Conflict, $"Only jobs pending approval can be rejected (current status: {job.Status}).");

        var recipients = new List<string>();
        var candidateIds = new List<string>();
        var lostRace = false;
        try
        {
        await AdminWriteTransaction.RunAsync(dbContext, async () =>
        {
            var now = clock.GetUtcNow().UtcDateTime;
            var affected = await dbContext.JobPostings
                .Where(row => row.Id == jobId && row.Status == JobStatus.PendingApproval)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(row => row.Status, JobStatus.Rejected)
                    .SetProperty(row => row.ReviewedAt, now)
                    .SetProperty(row => row.ReviewedByAdminId, adminUserId)
                    .SetProperty(row => row.RejectionReason, trimmed),
                    cancellationToken);
            if (affected == 0)
            {
                lostRace = true;
                throw new DbUpdateConcurrencyException("Job changed concurrently.");
            }
            await ReloadTrackedJobAsync(jobId, cancellationToken);
            // A job sent back for review after going live can be rejected with live applications:
            // close them (and their scheduled interviews) exactly as on removal, keeping Rejected.
            candidateIds = (await JobClosure.RejectOpenApplicationsForJobAsync(
                dbContext, job, adminUserId, ApplicationHistoryNotes.JobRejectedByAdmin, now, cancellationToken)).CandidateUserIds;
            recipients = (await CompanyMemberNotifier.StageForActiveMembersWithRecipientsAsync(
                dbContext,
                job.CompanyProfileId,
                NotificationKinds.JobReview,
                "Job rejected",
                $"\"{job.Title}\" was rejected by an administrator. Reason: {trimmed}",
                job.Id,
                now,
                cancellationToken)).Recipients;
            await dbContext.SaveChangesAsync(cancellationToken);

            await auditService.LogAsync(
                AuditActions.JobReject,
                AuditTargetTypes.Job,
                job.Id.ToString(),
                $"Rejected job '{job.Title}' at '{job.Company.CompanyName}': {trimmed}");
        }, cancellationToken);
        }
        catch (DbUpdateConcurrencyException) when (lostRace)
        {
            return ServiceResult.Fail(ServiceErrorType.Conflict, "This job was already decided by someone else.");
        }
        await NotifyRecipientsAsync(recipients, "Job rejected", cancellationToken);
        await NotifyRecipientsAsync(candidateIds, "Application closed", cancellationToken);

        logger.LogInformation("Admin {AdminId} rejected job posting {JobId}. Reason: {Reason}", adminUserId, jobId, trimmed);
        return ServiceResult.Ok();
    }

    public async Task<ServiceResult<int>> RemoveAsync(
        int jobId,
        string adminUserId,
        string reason,
        CancellationToken cancellationToken = default)
    {
        AdminWriteTransaction.EnsureNone(dbContext);
        var trimmed = reason?.Trim();
        if (string.IsNullOrEmpty(trimmed))
            return ServiceResult<int>.Fail(ServiceErrorType.Validation, "A removal reason is required.");
        if (trimmed.Length > MaxReasonLength)
            return ServiceResult<int>.Fail(ServiceErrorType.Validation, $"The reason must be at most {MaxReasonLength} characters.");

        var job = await dbContext.JobPostings
            .Include(j => j.Company)
            .Include(j => j.Applications)
            .ThenInclude(application => application.Candidate)
            .FirstOrDefaultAsync(j => j.Id == jobId, cancellationToken);
        if (job is null)
            return ServiceResult<int>.Fail(ServiceErrorType.NotFound, "Job posting not found.");
        if (job.ModeratedAt is not null)
            return ServiceResult<int>.Fail(ServiceErrorType.Conflict, "This job has already been removed.");

        var rejected = 0;
        var memberIds = new List<string>();
        var candidateIds = new List<string>();
        var lostRace = false;
        var reloadLostRace = false;
        try
        {
        await AdminWriteTransaction.RunAsync(dbContext, async () =>
        {
            var now = clock.GetUtcNow().UtcDateTime;
            var affected = await dbContext.JobPostings
                .Where(row => row.Id == jobId && row.ModeratedAt == null)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(row => row.Status, JobStatus.Closed)
                    .SetProperty(row => row.ModeratedAt, now)
                    .SetProperty(row => row.ModeratedByAdminId, adminUserId)
                    .SetProperty(row => row.ModerationReason, trimmed)
                    // A removed job is never shown again, so a running feature window ends with it (no refund).
                    .SetProperty(row => row.FeaturedUntil, row => row.FeaturedUntil > now ? now : row.FeaturedUntil),
                    cancellationToken);
            if (affected == 0)
            {
                lostRace = true;
                throw new DbUpdateConcurrencyException("Job changed concurrently.");
            }
            try
            {
                await ReloadTrackedJobAsync(jobId, cancellationToken);
            }
            catch (DbUpdateConcurrencyException)
            {
                reloadLostRace = true;
                throw;
            }
            // Re-query open applications by job id in-tx: the pre-tx collection misses gap-created
            // applications and can overwrite gap-withdrawn ones with stale tracked state.
            var openStatuses = JobClosure.OpenStatuses.ToList();
            var freshApplications = await dbContext.Applications
                .Include(application => application.Candidate)
                .Where(application => application.JobPostingId == jobId
                    && openStatuses.Contains(application.CurrentStatus))
                .ToListAsync(cancellationToken);
            try
            {
                foreach (var application in freshApplications)
                    await dbContext.Entry(application).ReloadAsync(cancellationToken);
            }
            catch (DbUpdateConcurrencyException)
            {
                // Row deleted between the re-query and the reload: a conflict, not a 500.
                reloadLostRace = true;
                throw;
            }
            var closureResult = await JobClosure.RejectOpenApplicationsForAdminAsync(
                dbContext, job, freshApplications, adminUserId, ApplicationHistoryNotes.JobRemovedByAdmin, now, cancellationToken);
            rejected = closureResult.Rejected;
            candidateIds = closureResult.CandidateUserIds;
            memberIds = (await CompanyMemberNotifier.StageForActiveMembersWithRecipientsAsync(
                dbContext,
                job.CompanyProfileId,
                NotificationKinds.JobModeration,
                "Job removed by admin",
                $"\"{job.Title}\" was removed by an administrator and can no longer be reopened. Reason: {trimmed}",
                job.Id,
                now,
                cancellationToken)).Recipients;
            await dbContext.SaveChangesAsync(cancellationToken);

            await auditService.LogAsync(
                AuditActions.JobRemove,
                AuditTargetTypes.Job,
                job.Id.ToString(),
                $"Removed job '{job.Title}' at '{job.Company.CompanyName}' ({rejected} open application(s) closed): {trimmed}");
        }, cancellationToken);
        }
        catch (DbUpdateConcurrencyException) when (lostRace || reloadLostRace)
        {
            return ServiceResult<int>.Fail(ServiceErrorType.Conflict,
                lostRace ? "This job was already removed by someone else." : "This job changed concurrently; try again.");
        }
        await NotifyRecipientsAsync(memberIds, "Job removed by admin", cancellationToken);
        await NotifyRecipientsAsync(candidateIds, "Application closed", cancellationToken);

        logger.LogInformation(
            "Admin {AdminId} removed job posting {JobId}; {Rejected} open applications closed. Reason: {Reason}",
            adminUserId, jobId, rejected, trimmed);
        return ServiceResult<int>.Ok(rejected);
    }

    private async Task ReloadTrackedJobAsync(int jobId, CancellationToken cancellationToken)
    {
        var entry = dbContext.ChangeTracker.Entries<JobPosting>()
            .FirstOrDefault(e => e.Entity.Id == jobId);
        if (entry is not null)
            await entry.ReloadAsync(cancellationToken);
    }

    private async Task NotifyRecipientsAsync(List<string> userIds, string title, CancellationToken cancellationToken)
    {
        if (broadcaster is null)
            return;
        foreach (var userId in userIds)
            await broadcaster.NotifyAsync(userId, title, cancellationToken);
    }

    private Task<JobPosting?> FindAsync(int jobId, CancellationToken cancellationToken) =>
        dbContext.JobPostings
            .Include(j => j.Company)
            .FirstOrDefaultAsync(j => j.Id == jobId, cancellationToken);
}
