using hotjob.Data;
using hotjob.DTOs.Employer;
using hotjob.DTOs.Job;
using hotjob.Models.Users;
using hotjob.Services.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace hotjob.Services.Employer;

/// <summary>Company review viewing for employers backed by EF Core.</summary>
/// <param name="db">Application database context.</param>
/// <param name="logger">Logger for review access.</param>
public sealed class ReviewService(ApplicationDbContext db, ILogger<ReviewService> logger) : IReviewService
{
    public async Task<ServiceResult<PagedResponse<ReviewListItemDto>>> GetCompanyReviewsAsync(
        string? userId,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        var employer = await RequireActiveEmployerAsync(userId, cancellationToken);
        if (!employer.Success)
            return ServiceResult<PagedResponse<ReviewListItemDto>>.Fail(employer.ErrorType!.Value, employer.Errors);

        // Validate pagination parameters
        if (page < 1)
            return ServiceResult<PagedResponse<ReviewListItemDto>>.Fail(
                ServiceErrorType.Validation, "Page number must be at least 1.");
        if (pageSize < 1 || pageSize > 100)
            return ServiceResult<PagedResponse<ReviewListItemDto>>.Fail(
                ServiceErrorType.Validation, "Page size must be between 1 and 100.");

        var companyId = employer.Data!.CompanyProfileId;

        // Get total count of non-deleted reviews
        var totalCount = await db.Reviews
            .Where(r => r.CompanyProfileId == companyId)
            .Where(global::hotjob.Models.ReviewVisibility.IsPublic)
            .CountAsync(cancellationToken);

        // Get paginated reviews
        var offset = (long)(page - 1) * pageSize;
        var reviews = offset >= totalCount
            ? new List<ReviewListItemDto>()
            : await db.Reviews
            .AsNoTracking()
            .Include(r => r.Candidate).ThenInclude(c => c.User)
            .Where(r => r.CompanyProfileId == companyId)
            .Where(global::hotjob.Models.ReviewVisibility.IsPublic)
            .OrderByDescending(r => r.CreatedAt)
            .Skip((int)offset)
            .Take(pageSize)
            .Select(r => new ReviewListItemDto(
                r.Id,
                r.CandidateId,
                r.Candidate.FullName,
                r.RatingScore,
                r.ReviewText,
                r.CreatedAt))
            .ToListAsync(cancellationToken);

        logger.LogInformation(
            "Employer {UserId} viewed reviews page {Page} for company {CompanyId}.",
            userId, page, companyId);

        return ServiceResult<PagedResponse<ReviewListItemDto>>.Ok(new PagedResponse<ReviewListItemDto>
        {
            Items = reviews,
            TotalCount = totalCount,
            Page = page,
            PageSize = pageSize
        });
    }

    public async Task<ServiceResult<CompanyRatingStatsDto>> GetCompanyRatingStatsAsync(
        string? userId,
        CancellationToken cancellationToken = default)
    {
        var employer = await RequireActiveEmployerAsync(userId, cancellationToken);
        if (!employer.Success)
            return ServiceResult<CompanyRatingStatsDto>.Fail(employer.ErrorType!.Value, employer.Errors);

        var companyId = employer.Data!.CompanyProfileId;

        // Aggregate in the database: at most one row per star value comes back.
        var groups = await db.Reviews
            .AsNoTracking()
            .Where(r => r.CompanyProfileId == companyId)
            .Where(global::hotjob.Models.ReviewVisibility.IsPublic)
            .GroupBy(r => r.RatingScore)
            .Select(group => new { Score = group.Key, Count = group.Count() })
            .ToListAsync(cancellationToken);

        var totalReviews = groups.Sum(group => group.Count);
        var averageRating = totalReviews > 0
            ? groups.Sum(group => group.Score * group.Count) / (double)totalReviews
            : 0.0;

        int CountFor(int score) => groups.FirstOrDefault(group => group.Score == score)?.Count ?? 0;

        var stats = new CompanyRatingStatsDto
        {
            TotalReviews = totalReviews,
            AverageRating = Math.Round(averageRating, 2, MidpointRounding.AwayFromZero),
            FiveStarCount = CountFor(5),
            FourStarCount = CountFor(4),
            ThreeStarCount = CountFor(3),
            TwoStarCount = CountFor(2),
            OneStarCount = CountFor(1)
        };

        logger.LogInformation(
            "Employer {UserId} viewed rating stats for company {CompanyId}.",
            userId, companyId);

        return ServiceResult<CompanyRatingStatsDto>.Ok(stats);
    }

    private async Task<ServiceResult<global::hotjob.Models.Users.Employer>> RequireActiveEmployerAsync(
        string? userId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(userId))
            return ServiceResult<global::hotjob.Models.Users.Employer>.Fail(
                ServiceErrorType.Unauthorized, "Authentication required.");

        var employer = await db.Employers
            .AsNoTracking()
            .Include(e => e.Company)
            .SingleOrDefaultAsync(e => e.UserId == userId, cancellationToken);

        if (employer is null
            || employer.MembershipStatus != MembershipStatus.Active
            || !employer.IsActive
            || employer.Company?.IsActive != true
            || employer.Company?.Status != CompanyStatus.Approved)
            return ServiceResult<global::hotjob.Models.Users.Employer>.Fail(
                ServiceErrorType.Unauthorized, "Employer membership is not active.");

        return ServiceResult<global::hotjob.Models.Users.Employer>.Ok(employer);
    }
}
