using System.Data.Common;
using hotjob.Data;
using hotjob.Models;
using hotjob.Models.Users;
using hotjob.Services.Common;
using hotjob.Services.Employer;
using hotjob.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;

namespace hotjob.Tests;

/// <summary>Employer review reads (Services/Employer/ReviewService): membership guard, paging, deleted exclusion and stats bucketing.</summary>
public sealed class EmployerReviewServiceTests
{
    private static ReviewService CreateService(TestFixture fx) =>
        new(fx.Db, NullLogger<ReviewService>.Instance);

    private static async Task<string> SeedEmployerAsync(TestFixture fx, int companyId)
    {
        var user = await fx.SeedUserAsync("hr@example.com", "Str0ng!Pass1", AppRoles.Employer);
        fx.Db.Employers.Add(new Employer
        {
            UserId = user.Id,
            CompanyProfileId = companyId,
            FullName = "HR",
            MembershipStatus = MembershipStatus.Active
        });
        await fx.Db.SaveChangesAsync();
        fx.Db.ChangeTracker.Clear();
        return user.Id;
    }

    private static async Task<int> SeedCompanyAsync(TestFixture fx)
    {
        var company = new CompanyProfile { CompanyName = "Reviewed Co", Status = CompanyStatus.Approved };
        fx.Db.CompanyProfiles.Add(company);
        await fx.Db.SaveChangesAsync();
        return company.Id;
    }

    private static async Task SeedReviewsAsync(TestFixture fx, int companyId, params int[] scores)
    {
        var baseTime = DateTime.UtcNow.AddDays(-1);
        for (var i = 0; i < scores.Length; i++)
        {
            var user = await fx.SeedUserAsync($"reviewer{i}@example.com", "Str0ng!Pass1", AppRoles.Candidate);
            var candidate = new Candidate { UserId = user.Id, FullName = $"Reviewer {i}" };
            fx.Db.Candidates.Add(candidate);
            await fx.Db.SaveChangesAsync();
            fx.Db.Reviews.Add(new Review
            {
                CompanyProfileId = companyId,
                CandidateId = candidate.Id,
                RatingScore = scores[i],
                ReviewText = $"Review {i}",
                CreatedAt = baseTime.AddMinutes(i)
            });
            await fx.Db.SaveChangesAsync();
        }

        fx.Db.ChangeTracker.Clear();
    }

    [Fact]
    public async Task GetCompanyReviews_PagedExcludesDeleted_AndStatsBucket()
    {
        await using var fx = await TestFixture.CreateAsync();
        var companyId = await SeedCompanyAsync(fx);
        var ownerId = await SeedEmployerAsync(fx, companyId);
        await SeedReviewsAsync(fx, companyId, 5, 4, 4, 1);
        // A deleted 5 must not count anywhere.
        var spyUser = await fx.SeedUserAsync("reviewer-spam@example.com", "Str0ng!Pass1", AppRoles.Candidate);
        var deletedCandidate = new Candidate { UserId = spyUser.Id, FullName = "Spam" };
        fx.Db.Candidates.Add(deletedCandidate);
        await fx.Db.SaveChangesAsync();
        fx.Db.Reviews.Add(new Review
        {
            CompanyProfileId = companyId,
            CandidateId = deletedCandidate.Id,
            RatingScore = 5,
            ReviewText = "Spam",
            CreatedAt = DateTime.UtcNow,
            IsDeleted = true
        });
        await fx.Db.SaveChangesAsync();
        fx.Db.ChangeTracker.Clear();
        var svc = CreateService(fx);

        var page = await svc.GetCompanyReviewsAsync(ownerId, page: 1, pageSize: 2);
        Assert.True(page.Success, string.Join("; ", page.Errors));
        Assert.Equal(4, page.Data!.TotalCount);
        Assert.Equal(2, page.Data.Items.Count);
        // Newest first: the rating-1 review was seeded last among visible ones.
        Assert.Equal(1, page.Data.Items[0].RatingScore);

        var stats = await svc.GetCompanyRatingStatsAsync(ownerId);
        Assert.True(stats.Success, string.Join("; ", stats.Errors));
        Assert.Equal(4, stats.Data!.TotalReviews);
        Assert.Equal(3.5, stats.Data.AverageRating);
        Assert.Equal(1, stats.Data.FiveStarCount);
        Assert.Equal(2, stats.Data.FourStarCount);
        Assert.Equal(0, stats.Data.ThreeStarCount);
        Assert.Equal(0, stats.Data.TwoStarCount);
        Assert.Equal(1, stats.Data.OneStarCount);
    }

    [Theory]
    [InlineData(0, 10)]
    [InlineData(1, 0)]
    [InlineData(1, 101)]
    public async Task GetCompanyReviews_InvalidPaging_ReturnsValidation(int page, int pageSize)
    {
        await using var fx = await TestFixture.CreateAsync();
        var companyId = await SeedCompanyAsync(fx);
        var ownerId = await SeedEmployerAsync(fx, companyId);

        var result = await CreateService(fx).GetCompanyReviewsAsync(ownerId, page, pageSize);

        Assert.False(result.Success);
        Assert.Equal(ServiceErrorType.Validation, result.ErrorType);
    }

    [Fact]
    public async Task GetCompanyReviews_LargePage_ReturnsEmptyWithoutOverflow()
    {
        await using var fx = await TestFixture.CreateAsync();
        var companyId = await SeedCompanyAsync(fx);
        var ownerId = await SeedEmployerAsync(fx, companyId);
        await SeedReviewsAsync(fx, companyId, 5, 3);

        var result = await CreateService(fx).GetCompanyReviewsAsync(ownerId, int.MaxValue, 50);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal(2, result.Data!.TotalCount);
        Assert.Empty(result.Data.Items);
    }

    [Fact]
    public async Task Reviews_SuspendedEmployer_ReturnsUnauthorized()
    {
        await using var fx = await TestFixture.CreateAsync();
        var companyId = await SeedCompanyAsync(fx);
        var ownerId = await SeedEmployerAsync(fx, companyId);
        fx.Db.Employers.Single(e => e.UserId == ownerId).IsActive = false;
        await fx.Db.SaveChangesAsync();
        fx.Db.ChangeTracker.Clear();
        var svc = CreateService(fx);

        var reviews = await svc.GetCompanyReviewsAsync(ownerId, 1, 10);
        var stats = await svc.GetCompanyRatingStatsAsync(ownerId);

        Assert.False(reviews.Success);
        Assert.Equal(ServiceErrorType.Unauthorized, reviews.ErrorType);
        Assert.False(stats.Success);
        Assert.Equal(ServiceErrorType.Unauthorized, stats.ErrorType);
    }

    [Fact]
    public async Task RatingStats_AggregatesInDatabase()
    {
        await using var fx = await TestFixture.CreateAsync();
        var companyId = await SeedCompanyAsync(fx);
        var ownerId = await SeedEmployerAsync(fx, companyId);
        await SeedReviewsAsync(fx, companyId, 5, 4, 4, 1);

        var captured = new List<string>();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(fx.Connection)
            .AddInterceptors(new SqlCaptureInterceptor(captured))
            .Options;
        await using var db = new ApplicationDbContext(options);
        var svc = new ReviewService(db, NullLogger<ReviewService>.Instance);

        var stats = await svc.GetCompanyRatingStatsAsync(ownerId);

        Assert.True(stats.Success, string.Join("; ", stats.Errors));
        Assert.Equal(4, stats.Data!.TotalReviews);
        Assert.Contains(captured, sql => sql.Contains("GROUP BY", StringComparison.OrdinalIgnoreCase));
    }

    private sealed class SqlCaptureInterceptor(List<string> captured) : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            captured.Add(command.CommandText);
            return ValueTask.FromResult(result);
        }
    }
}
