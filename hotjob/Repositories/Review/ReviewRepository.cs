using hotjob.Data;
using Microsoft.EntityFrameworkCore;

namespace hotjob.Repositories.Review;

public sealed class ReviewRepository(ApplicationDbContext dbContext) : IReviewRepository
{
    public async Task<(IReadOnlyList<Models.Review> Items, int TotalCount)> ListByCompanyAsync(
        int companyId,
        bool includeDeleted,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        page = Math.Max(page, 1);
        pageSize = Math.Clamp(pageSize, 1, 100);

        var query = DetailsQuery().Where(review => review.CompanyProfileId == companyId);

        if (!includeDeleted)
        {
            query = query.Where(Models.ReviewVisibility.IsPublic);
        }

        var total = await query.CountAsync(cancellationToken);
        var offset = (long)(page - 1) * pageSize;
        if (offset >= total)
        {
            return (Array.Empty<Models.Review>(), total);
        }

        var items = await query
            .OrderByDescending(review => review.CreatedAt)
            .ThenByDescending(review => review.Id)
            .Skip((int)offset)
            .Take(pageSize)
            .ToListAsync(cancellationToken);

        return (items, total);
    }

    public Task<Models.Review?> GetByIdAsync(
        int id,
        CancellationToken cancellationToken = default)
    {
        return DetailsQuery()
            .Where(review => review.Id == id)
            .FirstOrDefaultAsync(cancellationToken);
    }

    public async Task<(double AverageRating, int TotalCount)> GetCompanyRatingStatsAsync(
        int companyId,
        CancellationToken cancellationToken = default)
    {
        var groups = await dbContext.Reviews
            .AsNoTracking()
            .Where(review => review.CompanyProfileId == companyId)
            .Where(Models.ReviewVisibility.IsPublic)
            .GroupBy(review => review.RatingScore)
            .Select(group => new { Score = group.Key, Count = group.Count() })
            .ToListAsync(cancellationToken);

        var total = groups.Sum(group => group.Count);
        if (total == 0)
        {
            return (0.0, 0);
        }

        return (groups.Sum(group => group.Score * group.Count) / (double)total, total);
    }

    private IQueryable<Models.Review> DetailsQuery() =>
        dbContext.Reviews
            .AsNoTracking()
            .Include(review => review.Company)
            .Include(review => review.Candidate);
}
