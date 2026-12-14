using System.Data;
using System.Linq.Expressions;
using hotjob.Data;
using hotjob.DTOs.Company;
using hotjob.DTOs.Job;
using hotjob.Models;
using hotjob.Models.Application;
using hotjob.Models.Users;
using hotjob.Repositories.Company;
using hotjob.Services.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace hotjob.Services.Company;

public sealed class CompanyService(
    ICompanyRepository repository,
    ApplicationDbContext dbContext,
    TimeProvider timeProvider,
    ILogger<CompanyService> logger) : ICompanyService
{
    public const int PageSize = 20;
    public const int ReviewPageSize = 5;

    public async Task<ServiceResult<PagedResponse<CompanyListItemDto>>> ListAsync(
        CompanyListQuery query,
        CancellationToken cancellationToken = default)
    {
        if (query is null)
            return ServiceResult<PagedResponse<CompanyListItemDto>>.Fail(ServiceErrorType.Validation, "Query is required.");

        var page = Math.Max(query.Page, 1);
        var (items, total) = await repository.ListApprovedAsync(
            query.Search, query.Industries, query.Locations, page, PageSize, cancellationToken);

        var ratings = await LoadRatingsAsync(items.Select(company => company.Id).ToList(), cancellationToken);

        logger.LogDebug("Listed {Count} companies (page {Page}, total {Total}).", items.Count, page, total);

        return ServiceResult<PagedResponse<CompanyListItemDto>>.Ok(new PagedResponse<CompanyListItemDto>
        {
            Items = items.Select(company =>
            {
                var rating = ratings.GetValueOrDefault(company.Id);
                return new CompanyListItemDto(
                    company.Id,
                    company.CompanyName,
                    company.Industry,
                    company.Location,
                    company.Scale,
                    company.LogoUrl,
                    company.Description,
                    rating.Count == 0 ? null : Math.Round(rating.Average, 1, MidpointRounding.AwayFromZero),
                    rating.Count);
            }).ToList(),
            TotalCount = total,
            Page = page,
            PageSize = PageSize
        });
    }

    public async Task<ServiceResult<CompanyFilterOptionsDto>> GetFilterOptionsAsync(
        CancellationToken cancellationToken = default)
    {
        var (industries, locations) = await repository.ListFilterOptionsAsync(cancellationToken);
        return ServiceResult<CompanyFilterOptionsDto>.Ok(new CompanyFilterOptionsDto(industries, locations));
    }

    public async Task<ServiceResult<CompanyDetailDto>> GetDetailAsync(
        int id,
        CancellationToken cancellationToken = default)
    {
        if (id <= 0)
            return ServiceResult<CompanyDetailDto>.Fail(ServiceErrorType.NotFound, "Company not found.");

        var company = await repository.GetApprovedByIdAsync(id, cancellationToken);
        if (company is null)
            return ServiceResult<CompanyDetailDto>.Fail(ServiceErrorType.NotFound, "Company not found.");

        var ownerName = await repository.GetOwnerNameAsync(id, cancellationToken);
        var rating = await dbContext.Reviews
            .AsNoTracking()
            .Where(review => review.CompanyProfileId == id)
            .Where(ReviewVisibility.IsPublic)
            .GroupBy(review => review.CompanyProfileId)
            .Select(group => new
            {
                Average = group.Average(review => (double)review.RatingScore),
                Count = group.Count()
            })
            .FirstOrDefaultAsync(cancellationToken);

        return ServiceResult<CompanyDetailDto>.Ok(new CompanyDetailDto(
            company.Id,
            company.CompanyName,
            company.Industry,
            company.Location,
            company.Scale,
            company.LogoUrl,
            company.Description,
            company.Website,
            ownerName,
            rating is null ? null : Math.Round(rating.Average, 1, MidpointRounding.AwayFromZero),
            rating?.Count ?? 0));
    }

    public async Task<ServiceResult<PagedResponse<CompanyReviewDto>>> GetReviewsAsync(
        int companyId,
        int page,
        CancellationToken cancellationToken = default)
    {
        page = Math.Max(page, 1);
        var (items, total) = await repository.ListReviewsAsync(companyId, page, ReviewPageSize, cancellationToken);

        return ServiceResult<PagedResponse<CompanyReviewDto>>.Ok(new PagedResponse<CompanyReviewDto>
        {
            Items = items.Select(review => new CompanyReviewDto(
                review.Id,
                review.RatingScore,
                review.ReviewText,
                review.Candidate?.FullName ?? "Anonymous",
                review.CreatedAt)).ToList(),
            TotalCount = total,
            Page = page,
            PageSize = ReviewPageSize
        });
    }

    public async Task<ServiceResult<CompanyReviewDto>> CreateReviewAsync(
        string? userId,
        int companyId,
        CreateReviewRequest request,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userId))
            return ServiceResult<CompanyReviewDto>.Fail(ServiceErrorType.Unauthorized, "Not signed in.");

        if (ValidateReview(request, out var reviewText) is { } validationError)
            return validationError;

        var candidate = await dbContext.Candidates
            .AsNoTracking()
            .Where(row => row.UserId == userId)
            .Select(row => new { row.Id, row.FullName })
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        if (candidate is null)
            return ServiceResult<CompanyReviewDto>.Fail(ServiceErrorType.NotFound, "Candidate profile not found.");

        var companyExists = await dbContext.CompanyProfiles
            .AsNoTracking()
            .Where(CompanyVisibility.IsPublic)
            .AnyAsync(company => company.Id == companyId, cancellationToken)
            .ConfigureAwait(false);

        if (!companyExists)
            return ServiceResult<CompanyReviewDto>.Fail(ServiceErrorType.NotFound, "Company not found.");

        // A dual-profile user must not review (or boost) their own company.
        var isOwnCompany = await dbContext.Employers
            .AsNoTracking()
            .AnyAsync(employer => employer.UserId == userId && employer.CompanyProfileId == companyId, cancellationToken)
            .ConfigureAwait(false);
        if (isOwnCompany)
            return ServiceResult<CompanyReviewDto>.Fail(ServiceErrorType.Validation, "You cannot review your own company.");

        if (!await HasQualifyingApplicationAsync(candidate.Id, companyId, cancellationToken).ConfigureAwait(false))
            return ServiceResult<CompanyReviewDto>.Fail(ServiceErrorType.Validation, NeverAppliedMessage);

        // A hidden review does not permanently consume the one-review slot: resubmitting
        // revises that same row (audit trail kept) and makes it public again. The gates
        // above run first, so a hidden review never goes public without rechecking them.
        var existingReview = await dbContext.Reviews
            .FirstOrDefaultAsync(
                review => review.CompanyProfileId == companyId && review.CandidateId == candidate.Id,
                cancellationToken)
            .ConfigureAwait(false);

        if (existingReview is { IsDeleted: false })
            return ServiceResult<CompanyReviewDto>.Fail(
                ServiceErrorType.Conflict, "You already reviewed this company.");

        if (existingReview is not null)
        {
            // Unhiding is an edit: the pending-report freeze applies here too, enforced
            // inside the UPDATE itself (NOT EXISTS) so a report committed between any
            // check and the write cannot be bypassed.
            var affected = await dbContext.Reviews
                .Where(row => row.Id == existingReview.Id
                    && row.CandidateId == candidate.Id
                    && row.IsDeleted
                    && !dbContext.ReviewReports.Any(
                        report => report.ReviewId == existingReview.Id && report.Status == ReviewReportStatus.Pending)
                    && dbContext.Applications.Any(application => application.CandidateId == candidate.Id
                        && application.JobPosting.CompanyProfileId == companyId
                        && (application.CurrentStatus == ApplicationStatus.Viewed
                            || application.CurrentStatus == ApplicationStatus.Shortlisted
                            || application.CurrentStatus == ApplicationStatus.Interviewing
                            || application.CurrentStatus == ApplicationStatus.Offered
                            || application.CurrentStatus == ApplicationStatus.Rejected))
                    && !dbContext.Employers.Any(
                        employer => employer.UserId == userId && employer.CompanyProfileId == companyId))
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(row => row.RatingScore, request.RatingScore)
                    .SetProperty(row => row.ReviewText, reviewText)
                    .SetProperty(row => row.IsDeleted, false)
                    .SetProperty(row => row.DeletedAt, (DateTime?)null)
                    .SetProperty(row => row.DeletedByAdminId, (string?)null)
                    .SetProperty(row => row.DeletionReason, (string?)null),
                    cancellationToken)
                .ConfigureAwait(false);
            if (affected == 0)
            {
                // Discriminate why the atomic guard rejected the write.
                var isOwnCompanyNow = await dbContext.Employers
                    .AsNoTracking()
                    .AnyAsync(employer => employer.UserId == userId && employer.CompanyProfileId == companyId, cancellationToken)
                    .ConfigureAwait(false);
                if (isOwnCompanyNow)
                    return ServiceResult<CompanyReviewDto>.Fail(ServiceErrorType.Validation, "You cannot review your own company.");

                if (!await HasQualifyingApplicationAsync(candidate.Id, companyId, cancellationToken).ConfigureAwait(false))
                    return ServiceResult<CompanyReviewDto>.Fail(ServiceErrorType.Validation, NeverAppliedMessage);

                var hasPendingReport = await dbContext.ReviewReports
                    .AsNoTracking()
                    .AnyAsync(
                        report => report.ReviewId == existingReview.Id && report.Status == ReviewReportStatus.Pending,
                        cancellationToken)
                    .ConfigureAwait(false);
                return ServiceResult<CompanyReviewDto>.Fail(
                    ServiceErrorType.Conflict,
                    hasPendingReport ? PendingReportMessage : "This review changed concurrently; try again.");
            }
            await dbContext.Entry(existingReview).ReloadAsync(cancellationToken).ConfigureAwait(false);

            logger.LogInformation("Candidate {CandidateId} resubmitted hidden review {ReviewId} for company {CompanyId}.", candidate.Id, existingReview.Id, companyId);
            return ServiceResult<CompanyReviewDto>.Ok(new CompanyReviewDto(
                existingReview.Id,
                existingReview.RatingScore,
                existingReview.ReviewText,
                candidate.FullName,
                existingReview.CreatedAt));
        }

        var now = timeProvider.GetUtcNow().UtcDateTime;
        var review = new Review
        {
            CompanyProfileId = companyId,
            CandidateId = candidate.Id,
            RatingScore = request.RatingScore,
            ReviewText = reviewText,
            CreatedAt = now
        };
        dbContext.Reviews.Add(review);

        try
        {
            await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException)
        {
            // Unique (company, candidate) index: a concurrent submit already stored one.
            dbContext.Entry(review).State = EntityState.Detached;
            return ServiceResult<CompanyReviewDto>.Fail(
                ServiceErrorType.Conflict, "You already reviewed this company.");
        }

        logger.LogInformation("Candidate {CandidateId} reviewed company {CompanyId}.", candidate.Id, companyId);

        return ServiceResult<CompanyReviewDto>.Ok(new CompanyReviewDto(
            review.Id,
            review.RatingScore,
            review.ReviewText,
            candidate.FullName,
            review.CreatedAt));
    }

    public async Task<ServiceResult> ReportReviewAsync(
        string? userId,
        int reviewId,
        ReportReviewRequest request,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userId))
            return ServiceResult.Fail(ServiceErrorType.Unauthorized, "Sign in to report a review.");
        if (request is null || !Enum.IsDefined(request.Reason))
            return ServiceResult.Fail(ServiceErrorType.Validation, "Choose a reason for the report.");

        var details = string.IsNullOrWhiteSpace(request.Details) ? null : request.Details.Trim();
        if (details is { Length: > 500 })
            return ServiceResult.Fail(ServiceErrorType.Validation, "Details must be 500 characters or fewer.");
        if (request.Reason == ReviewReportReason.Other && details is null)
            return ServiceResult.Fail(ServiceErrorType.Validation, "Describe the problem when choosing \"Other\".");

        // Only reviews the public can currently see can be reported: visible, on a public
        // company, and written by a still-active author (locked authors are not public).
        var review = await dbContext.Reviews
            .AsNoTracking()
            .Where(row => row.Id == reviewId
                && row.Company.Status == CompanyStatus.Approved
                && row.Company.IsActive)
            .Where(ReviewVisibility.IsPublic)
            .Select(row => new { row.Id, AuthorUserId = row.Candidate.UserId })
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        if (review is null)
            return ServiceResult.Fail(ServiceErrorType.NotFound, "Review not found.");
        if (review.AuthorUserId == userId)
            return ServiceResult.Fail(ServiceErrorType.Validation, "You cannot report your own review.");

        var alreadyReported = await dbContext.ReviewReports
            .AsNoTracking()
            .AnyAsync(report => report.ReviewId == reviewId && report.ReporterUserId == userId, cancellationToken)
            .ConfigureAwait(false);
        if (alreadyReported)
            return ServiceResult.Fail(ServiceErrorType.Conflict, "You already reported this review.");

        var report = new ReviewReport
        {
            ReviewId = reviewId,
            ReporterUserId = userId,
            Reason = request.Reason,
            Details = details,
            CreatedAt = timeProvider.GetUtcNow().UtcDateTime
        };
        dbContext.ReviewReports.Add(report);
        try
        {
            await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException)
        {
            // Unique (review, reporter) index: a concurrent submit already stored one.
            dbContext.Entry(report).State = EntityState.Detached;
            return ServiceResult.Fail(ServiceErrorType.Conflict, "You already reported this review.");
        }

        logger.LogInformation("User {UserId} reported review {ReviewId} ({Reason}).", userId, reviewId, request.Reason);
        return ServiceResult.Ok();
    }

    /// <summary>Same rating/text rules for creating and editing a review; null means valid.</summary>
    private static ServiceResult<CompanyReviewDto>? ValidateReview(CreateReviewRequest? request, out string? reviewText)
    {
        reviewText = null;
        if (request is null)
            return ServiceResult<CompanyReviewDto>.Fail(ServiceErrorType.Validation, "Review data is required.");
        if (request.RatingScore is < 1 or > 5)
            return ServiceResult<CompanyReviewDto>.Fail(ServiceErrorType.Validation, "Rating must be between 1 and 5.");
        reviewText = string.IsNullOrWhiteSpace(request.ReviewText) ? null : request.ReviewText.Trim();
        if (reviewText is { Length: > 2000 })
            return ServiceResult<CompanyReviewDto>.Fail(
                ServiceErrorType.Validation, "Review text must be 2000 characters or fewer.");
        return null;
    }

    private const string HiddenReviewMessage = "A moderator hid this review, so it cannot be changed.";
    private const string PendingReportMessage =
        "This review has pending reports and cannot be edited until a moderator resolves them.";

    public async Task<ServiceResult<CompanyReviewDto>> UpdateMyReviewAsync(
        string? userId,
        int reviewId,
        CreateReviewRequest request,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userId))
            return ServiceResult<CompanyReviewDto>.Fail(ServiceErrorType.Unauthorized, "Not signed in.");

        if (ValidateReview(request, out var reviewText) is { } validationError)
            return validationError;

        var candidate = await dbContext.Candidates
            .AsNoTracking()
            .Where(row => row.UserId == userId)
            .Select(row => new { row.Id, row.FullName })
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        if (candidate is null)
            return ServiceResult<CompanyReviewDto>.Fail(ServiceErrorType.NotFound, "Candidate profile not found.");

        var review = await dbContext.Reviews
            .AsNoTracking()
            .Where(row => row.Id == reviewId && row.CandidateId == candidate.Id)
            .Select(row => new { row.Id, row.CompanyProfileId, row.IsDeleted, row.CreatedAt, row.RatingScore, row.ReviewText })
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        if (review is null)
            return ServiceResult<CompanyReviewDto>.Fail(ServiceErrorType.NotFound, "Review not found.");

        // Create-time gates apply only when unhiding: a hidden review must pass them
        // before going public again. Editing an already-public review is governed by
        // ownership (above) and the pending-report freeze only — an author whose
        // application was later withdrawn keeps editing their public review.
        if (review.IsDeleted)
        {
            var isOwnCompany = await dbContext.Employers
                .AsNoTracking()
                .AnyAsync(employer => employer.UserId == userId && employer.CompanyProfileId == review.CompanyProfileId, cancellationToken)
                .ConfigureAwait(false);
            if (isOwnCompany)
                return ServiceResult<CompanyReviewDto>.Fail(ServiceErrorType.Validation, "You cannot review your own company.");

            if (!await HasQualifyingApplicationAsync(candidate.Id, review.CompanyProfileId, cancellationToken).ConfigureAwait(false))
                return ServiceResult<CompanyReviewDto>.Fail(ServiceErrorType.Validation, NeverAppliedMessage);
        }

        // The write itself is guarded against the snapshot, so nothing that landed after
        // the snapshot/gates above (a moderator hide, a withdrawal, an employer row, a
        // pending report) can be overwritten. Visible and hidden updates differ:
        // visible requires still-visible; hidden requires still-hidden plus the gates
        // re-evaluated atomically (EXISTS qualifying application, NOT EXISTS own-company
        // employer), plus the pending-report freeze in all cases.
        var update = review.IsDeleted
            ? dbContext.Reviews.Where(row => row.Id == reviewId
                && row.CandidateId == candidate.Id
                && row.IsDeleted
                && !dbContext.ReviewReports.Any(
                    report => report.ReviewId == reviewId && report.Status == ReviewReportStatus.Pending)
                && dbContext.Applications.Any(application => application.CandidateId == candidate.Id
                    && application.JobPosting.CompanyProfileId == review.CompanyProfileId
                    && (application.CurrentStatus == ApplicationStatus.Viewed
                        || application.CurrentStatus == ApplicationStatus.Shortlisted
                        || application.CurrentStatus == ApplicationStatus.Interviewing
                        || application.CurrentStatus == ApplicationStatus.Offered
                        || application.CurrentStatus == ApplicationStatus.Rejected))
                && !dbContext.Employers.Any(
                    employer => employer.UserId == userId && employer.CompanyProfileId == review.CompanyProfileId))
            : dbContext.Reviews.Where(row => row.Id == reviewId
                && row.CandidateId == candidate.Id
                && !row.IsDeleted
                && !dbContext.ReviewReports.Any(
                    report => report.ReviewId == reviewId && report.Status == ReviewReportStatus.Pending));
        var affected = await update
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(row => row.RatingScore, request.RatingScore)
                .SetProperty(row => row.ReviewText, reviewText)
                .SetProperty(row => row.IsDeleted, false)
                .SetProperty(row => row.DeletedAt, (DateTime?)null)
                .SetProperty(row => row.DeletedByAdminId, (string?)null)
                .SetProperty(row => row.DeletionReason, (string?)null),
                cancellationToken)
            .ConfigureAwait(false);
        if (affected == 0 && !review.IsDeleted)
        {
            // MySQL reports 0 *changed* rows for a no-op visible edit (same rating/text,
            // deletion fields already null) even though the row matched. SQLite counts
            // matched rows, masking this. One folded re-read decides no-op success: every
            // condition (still visible, requested rating/text, owned, no pending report)
            // is evaluated in that single statement, so a report landing after it cannot
            // slip between separate checks and a false Ok.
            var isNoOpSuccess = await dbContext.Reviews
                .AsNoTracking()
                .AnyAsync(row => row.Id == reviewId
                    && row.CandidateId == candidate.Id
                    && !row.IsDeleted
                    && row.RatingScore == request.RatingScore
                    && row.ReviewText == reviewText
                    && !dbContext.ReviewReports.Any(
                        report => report.ReviewId == reviewId && report.Status == ReviewReportStatus.Pending),
                    cancellationToken)
                .ConfigureAwait(false);
            if (isNoOpSuccess)
            {
                logger.LogInformation("Candidate {CandidateId} edited review {ReviewId} (no changes).", candidate.Id, reviewId);
                await ReloadTrackedReviewAsync(reviewId, cancellationToken).ConfigureAwait(false);
                return ServiceResult<CompanyReviewDto>.Ok(new CompanyReviewDto(
                    reviewId, request.RatingScore, reviewText, candidate.FullName, review.CreatedAt));
            }
        }

        if (affected == 0)
        {
            var hasPendingReport = await dbContext.ReviewReports
                .AsNoTracking()
                .AnyAsync(
                    report => report.ReviewId == reviewId && report.Status == ReviewReportStatus.Pending,
                    cancellationToken)
                .ConfigureAwait(false);

            if (review.IsDeleted)
            {
                var isOwnCompanyNow = await dbContext.Employers
                    .AsNoTracking()
                    .AnyAsync(employer => employer.UserId == userId && employer.CompanyProfileId == review.CompanyProfileId, cancellationToken)
                    .ConfigureAwait(false);
                if (isOwnCompanyNow)
                    return ServiceResult<CompanyReviewDto>.Fail(ServiceErrorType.Validation, "You cannot review your own company.");

                if (!await HasQualifyingApplicationAsync(candidate.Id, review.CompanyProfileId, cancellationToken).ConfigureAwait(false))
                    return ServiceResult<CompanyReviewDto>.Fail(ServiceErrorType.Validation, NeverAppliedMessage);
            }

            return ServiceResult<CompanyReviewDto>.Fail(
                ServiceErrorType.Conflict,
                hasPendingReport ? PendingReportMessage : "This review changed concurrently; try again.");
        }

        // ExecuteUpdate bypasses tracking: refresh a caller-tracked copy, if any, so a
        // later SaveChanges on this context cannot replay stale values.
        await ReloadTrackedReviewAsync(reviewId, cancellationToken).ConfigureAwait(false);

        logger.LogInformation("Candidate {CandidateId} edited review {ReviewId}.", candidate.Id, reviewId);
        return ServiceResult<CompanyReviewDto>.Ok(new CompanyReviewDto(
            reviewId, request.RatingScore, reviewText, candidate.FullName, review.CreatedAt));
    }

    private async Task ReloadTrackedReviewAsync(int reviewId, CancellationToken cancellationToken)
    {
        var tracked = dbContext.ChangeTracker.Entries<Review>()
            .FirstOrDefault(entry => entry.Entity.Id == reviewId);
        if (tracked is not null)
            await tracked.ReloadAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<ServiceResult> DeleteMyReviewAsync(
        string? userId,
        int reviewId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userId))
            return ServiceResult.Fail(ServiceErrorType.Unauthorized, "Not signed in.");

        var candidateId = await dbContext.Candidates
            .AsNoTracking()
            .Where(row => row.UserId == userId)
            .Select(row => (int?)row.Id)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        if (candidateId is null)
            return ServiceResult.Fail(ServiceErrorType.NotFound, "Candidate profile not found.");

        // Serializable keeps a report or a moderator hide from landing between the checks and the delete,
        // where the cascade would erase reports without a moderation record.
        await using var transaction = await dbContext.Database
            .BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken)
            .ConfigureAwait(false);

        var review = await dbContext.Reviews
            .FirstOrDefaultAsync(row => row.Id == reviewId && row.CandidateId == candidateId.Value, cancellationToken)
            .ConfigureAwait(false);
        if (review is null)
            return ServiceResult.Fail(ServiceErrorType.NotFound, "Review not found.");
        if (review.IsDeleted)
            return ServiceResult.Fail(ServiceErrorType.Conflict, HiddenReviewMessage);

        var hasReports = await dbContext.ReviewReports
            .AsNoTracking()
            .AnyAsync(report => report.ReviewId == review.Id, cancellationToken)
            .ConfigureAwait(false);
        if (hasReports)
            return ServiceResult.Fail(
                ServiceErrorType.Conflict,
                "This review has moderation reports and cannot be deleted. You can still edit it.");

        dbContext.Reviews.Remove(review);
        await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

        logger.LogInformation("Candidate {CandidateId} deleted review {ReviewId}.", candidateId.Value, review.Id);
        return ServiceResult.Ok();
    }

    private const string NeverAppliedMessage =
        "You can review a company only after applying to one of its jobs.";

    /// <summary>
    /// Only candidates whose application to one of the company's jobs reached a meaningful
    /// state may review it: the employer saw it (Viewed), advanced it (Shortlisted,
    /// Interviewing, Offered) or rejected it. A bare Pending application and a Withdrawn
    /// one never reached the company, so they do not qualify. Shared by create and eligibility.
    /// </summary>
    private Task<bool> HasQualifyingApplicationAsync(int candidateId, int companyId, CancellationToken cancellationToken) =>
        dbContext.Applications
            .AsNoTracking()
            .AnyAsync(QualifyingApplication(candidateId, companyId), cancellationToken);

    /// <summary>The qualifying-application predicate for the standalone gate query. The atomic
    /// UPDATE guards inline the same predicate: EF client-evaluates a pre-built expression
    /// nested inside another query instead of translating it as an EXISTS subquery.</summary>
    private static Expression<Func<Application, bool>> QualifyingApplication(int candidateId, int companyId) =>
        application => application.CandidateId == candidateId
            && application.JobPosting.CompanyProfileId == companyId
            && (application.CurrentStatus == ApplicationStatus.Viewed
                || application.CurrentStatus == ApplicationStatus.Shortlisted
                || application.CurrentStatus == ApplicationStatus.Interviewing
                || application.CurrentStatus == ApplicationStatus.Offered
                || application.CurrentStatus == ApplicationStatus.Rejected);

    public async Task<ServiceResult<ReviewEligibilityDto>> GetReviewEligibilityAsync(
        string? userId,
        int companyId,
        CancellationToken cancellationToken = default)
    {
        var mine = await GetMyReviewsAsync(userId, companyId, cancellationToken).ConfigureAwait(false);
        if (!mine.Success)
            return ServiceResult<ReviewEligibilityDto>.Fail(mine.ErrorType!.Value, mine.Errors);

        var existing = mine.Data!.FirstOrDefault();
        if (existing is not null && !existing.IsHidden)
        {
            return ServiceResult<ReviewEligibilityDto>.Ok(
                new ReviewEligibilityDto(false, "You already reviewed this company.", existing));
        }

        // Create-time gates run before the hidden-review early return below, mirroring
        // CreateReviewAsync/UpdateMyReviewAsync: a hidden review is only reported as
        // revisable when resubmitting it would pass the same gates.
        var companyIsPublic = await dbContext.CompanyProfiles
            .AsNoTracking()
            .Where(CompanyVisibility.IsPublic)
            .AnyAsync(company => company.Id == companyId, cancellationToken)
            .ConfigureAwait(false);
        if (!companyIsPublic)
            return ServiceResult<ReviewEligibilityDto>.Fail(ServiceErrorType.NotFound, "Company not found.");

        var candidateId = await dbContext.Candidates
            .AsNoTracking()
            .Where(row => row.UserId == userId)
            .Select(row => row.Id)
            .FirstAsync(cancellationToken)
            .ConfigureAwait(false);

        // Mirrors the create-time own-company rejection: insiders cannot review their own company.
        var isOwnCompany = await dbContext.Employers
            .AsNoTracking()
            .AnyAsync(employer => employer.UserId == userId && employer.CompanyProfileId == companyId, cancellationToken)
            .ConfigureAwait(false);
        if (isOwnCompany)
        {
            return ServiceResult<ReviewEligibilityDto>.Ok(
                new ReviewEligibilityDto(false, "You cannot review your own company.", existing));
        }

        var hasApplied = await HasQualifyingApplicationAsync(candidateId, companyId, cancellationToken).ConfigureAwait(false);
        if (!hasApplied)
        {
            return ServiceResult<ReviewEligibilityDto>.Ok(
                new ReviewEligibilityDto(false, NeverAppliedMessage, existing));
        }

        if (existing is not null)
        {
            // Hidden reviews can be revised and resubmitted on the same row (see UpdateMyReviewAsync).
            return ServiceResult<ReviewEligibilityDto>.Ok(
                new ReviewEligibilityDto(
                    true,
                    "Your review was hidden by a moderator. You can revise and resubmit it.",
                    existing));
        }

        return ServiceResult<ReviewEligibilityDto>.Ok(new ReviewEligibilityDto(true, null, null));
    }

    public async Task<ServiceResult<IReadOnlyList<MyReviewDto>>> GetMyReviewsAsync(
        string? userId,
        int? companyId = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userId))
            return ServiceResult<IReadOnlyList<MyReviewDto>>.Fail(ServiceErrorType.Unauthorized, "Not signed in.");

        var candidateId = await dbContext.Candidates
            .AsNoTracking()
            .Where(row => row.UserId == userId)
            .Select(row => (int?)row.Id)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        if (candidateId is null)
            return ServiceResult<IReadOnlyList<MyReviewDto>>.Fail(ServiceErrorType.NotFound, "Candidate profile not found.");

        // Scoped to the caller's CandidateId: nobody can list another candidate's reviews.
        var query = dbContext.Reviews
            .AsNoTracking()
            .Where(review => review.CandidateId == candidateId.Value);
        if (companyId.HasValue)
            query = query.Where(review => review.CompanyProfileId == companyId.Value);

        var reviews = await query
            .OrderByDescending(review => review.CreatedAt)
            .ThenByDescending(review => review.Id)
            .Select(review => new MyReviewDto(
                review.Id,
                review.CompanyProfileId,
                review.Company.CompanyName,
                review.RatingScore,
                review.ReviewText,
                review.CreatedAt,
                review.IsDeleted,
                review.IsDeleted ? review.DeletionReason : null))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return ServiceResult<IReadOnlyList<MyReviewDto>>.Ok(reviews);
    }

    private async Task<Dictionary<int, (double Average, int Count)>> LoadRatingsAsync(
        IReadOnlyCollection<int> companyIds,
        CancellationToken cancellationToken)
    {
        if (companyIds.Count == 0)
        {
            return new Dictionary<int, (double Average, int Count)>();
        }

        var rows = await dbContext.Reviews
            .AsNoTracking()
            .Where(review => companyIds.Contains(review.CompanyProfileId))
            .Where(ReviewVisibility.IsPublic)
            .GroupBy(review => review.CompanyProfileId)
            .Select(group => new
            {
                CompanyId = group.Key,
                Average = group.Average(review => (double)review.RatingScore),
                Count = group.Count()
            })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return rows.ToDictionary(row => row.CompanyId, row => (row.Average, row.Count));
    }
}
