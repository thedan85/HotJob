using hotjob.DTOs.Company;
using hotjob.Models;
using hotjob.Models.Users;
using hotjob.Repositories.Company;
using hotjob.Services.Common;
using hotjob.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace hotjob.Tests.CompanyTests;

/// <summary>P2: candidates submit, validate and view their own company reviews.</summary>
public sealed class CandidateReviewTests
{
    private static global::hotjob.Services.Company.CompanyService CreateService(TestFixture fx) =>
        new(
            new CompanyRepository(fx.Db),
            fx.Db,
            TimeProvider.System,
            NullLogger<global::hotjob.Services.Company.CompanyService>.Instance);

    [Theory]
    [InlineData(0)]
    [InlineData(6)]
    public async Task RatingOutsideOneToFive_IsRejected(int rating)
    {
        await using var fx = await TestFixture.CreateAsync();
        var (candidate, _) = await MatchTestData.CreateCandidateAsync(fx, "lan@example.com");
        var company = await MatchTestData.CreateCompanyAsync(fx);

        var result = await CreateService(fx).CreateReviewAsync(
            candidate.UserId, company.Id, new CreateReviewRequest { RatingScore = rating });

        Assert.Equal(ServiceErrorType.Validation, result.ErrorType);
        Assert.Empty(await fx.Db.Reviews.ToListAsync());
    }

    [Fact]
    public async Task TextOver2000Characters_IsRejected_AndWhitespaceTextIsStoredAsNull()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (candidate, resume) = await MatchTestData.CreateCandidateAsync(fx, "lan@example.com");
        var first = await MatchTestData.CreateCompanyAsync(fx);
        var second = await MatchTestData.CreateCompanyAsync(fx);
        await MatchTestData.ApplyToCompanyAsync(fx, candidate, resume, first.Id);
        await MatchTestData.ApplyToCompanyAsync(fx, candidate, resume, second.Id);
        var service = CreateService(fx);

        var tooLong = await service.CreateReviewAsync(
            candidate.UserId, first.Id, new CreateReviewRequest { RatingScore = 3, ReviewText = new string('a', 2001) });
        var blank = await service.CreateReviewAsync(
            candidate.UserId, second.Id, new CreateReviewRequest { RatingScore = 3, ReviewText = "   " });

        Assert.Equal(ServiceErrorType.Validation, tooLong.ErrorType);
        Assert.True(blank.Success);
        Assert.Null(blank.Data!.ReviewText);
    }

    [Theory]
    [InlineData(CompanyStatus.Pending)]
    [InlineData(CompanyStatus.Rejected)]
    public async Task UnapprovedCompany_CannotBeReviewed(CompanyStatus status)
    {
        await using var fx = await TestFixture.CreateAsync();
        var (candidate, _) = await MatchTestData.CreateCandidateAsync(fx, "lan@example.com");
        var company = new CompanyProfile { CompanyName = "Not yet", Status = status };
        fx.Db.CompanyProfiles.Add(company);
        await fx.Db.SaveChangesAsync();

        var result = await CreateService(fx).CreateReviewAsync(
            candidate.UserId, company.Id, new CreateReviewRequest { RatingScore = 4 });

        Assert.Equal(ServiceErrorType.NotFound, result.ErrorType);
    }

    [Fact]
    public async Task CandidateWhoNeverApplied_CannotReview_AndEligibilitySaysWhy()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (candidate, resume) = await MatchTestData.CreateCandidateAsync(fx, "lan@example.com");
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var otherCompany = await MatchTestData.CreateCompanyAsync(fx);
        await MatchTestData.ApplyToCompanyAsync(fx, candidate, resume, otherCompany.Id);
        var service = CreateService(fx);

        var eligibility = await service.GetReviewEligibilityAsync(candidate.UserId, company.Id);
        var created = await service.CreateReviewAsync(
            candidate.UserId, company.Id, new CreateReviewRequest { RatingScore = 5 });

        Assert.False(eligibility.Data!.CanReview);
        Assert.Contains("applying", eligibility.Data.Reason);
        Assert.Equal(ServiceErrorType.Validation, created.ErrorType);
        Assert.Empty(await fx.Db.Reviews.ToListAsync());
    }

    [Theory]
    [InlineData(hotjob.Models.Application.ApplicationStatus.Withdrawn)]
    [InlineData(hotjob.Models.Application.ApplicationStatus.Rejected)]
    public async Task AnyPastApplication_MakesTheCandidateEligible(hotjob.Models.Application.ApplicationStatus status)
    {
        await using var fx = await TestFixture.CreateAsync();
        var (candidate, resume) = await MatchTestData.CreateCandidateAsync(fx, "lan@example.com");
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var job = await MatchTestData.CreateJobAsync(fx, company.Id, []);
        await MatchTestData.CreateApplicationAsync(fx, job, resume, candidate, status);
        var service = CreateService(fx);

        Assert.True((await service.GetReviewEligibilityAsync(candidate.UserId, company.Id)).Data!.CanReview);
        Assert.True((await service.CreateReviewAsync(
            candidate.UserId, company.Id, new CreateReviewRequest { RatingScore = 4 })).Success);
        var after = await service.GetReviewEligibilityAsync(candidate.UserId, company.Id);
        Assert.False(after.Data!.CanReview);
        Assert.NotNull(after.Data.ExistingReview);
    }

    [Fact]
    public async Task DeactivatedCompany_IsHiddenAndCannotBeReviewed()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (candidate, resume) = await MatchTestData.CreateCandidateAsync(fx, "lan@example.com");
        var company = await MatchTestData.CreateCompanyAsync(fx);
        await MatchTestData.ApplyToCompanyAsync(fx, candidate, resume, company.Id);
        fx.Db.Reviews.Add(new Review { CompanyProfileId = company.Id, CandidateId = candidate.Id, RatingScore = 5 });
        company.IsActive = false;
        await fx.Db.SaveChangesAsync();
        var service = CreateService(fx);

        var list = await service.ListAsync(new CompanyListQuery());
        var detail = await service.GetDetailAsync(company.Id);
        var reviews = await service.GetReviewsAsync(company.Id, 1);

        Assert.DoesNotContain(list.Data!.Items, item => item.Id == company.Id);
        Assert.Equal(ServiceErrorType.NotFound, detail.ErrorType);
        Assert.Empty(reviews.Data!.Items);
    }

    [Fact]
    public async Task AnonymousUser_CannotReviewOrListReviews()
    {
        await using var fx = await TestFixture.CreateAsync();
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var service = CreateService(fx);

        var created = await service.CreateReviewAsync(null, company.Id, new CreateReviewRequest { RatingScore = 4 });
        var mine = await service.GetMyReviewsAsync(null);

        Assert.Equal(ServiceErrorType.Unauthorized, created.ErrorType);
        Assert.Equal(ServiceErrorType.Unauthorized, mine.ErrorType);
    }

    [Fact]
    public async Task MyReviews_ListsOnlyTheCallersReviews_NewestFirst_AndFlagsHiddenOnes()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (lan, _) = await MatchTestData.CreateCandidateAsync(fx, "lan@example.com");
        var (minh, _) = await MatchTestData.CreateCandidateAsync(fx, "minh@example.com");
        var older = await MatchTestData.CreateCompanyAsync(fx);
        var newer = await MatchTestData.CreateCompanyAsync(fx);
        fx.Db.Reviews.AddRange(
            new Review { CompanyProfileId = older.Id, CandidateId = lan.Id, RatingScore = 2, CreatedAt = DateTime.UtcNow.AddDays(-3), IsDeleted = true },
            new Review { CompanyProfileId = newer.Id, CandidateId = lan.Id, RatingScore = 5, ReviewText = "Great", CreatedAt = DateTime.UtcNow },
            new Review { CompanyProfileId = newer.Id, CandidateId = minh.Id, RatingScore = 1, ReviewText = "Not mine" });
        await fx.Db.SaveChangesAsync();
        var service = CreateService(fx);

        var mine = await service.GetMyReviewsAsync(lan.UserId);
        var forOneCompany = await service.GetMyReviewsAsync(lan.UserId, older.Id);

        Assert.True(mine.Success);
        Assert.Equal(new[] { newer.Id, older.Id }, mine.Data!.Select(review => review.CompanyId));
        Assert.Equal(new[] { false, true }, mine.Data.Select(review => review.IsHidden));
        Assert.DoesNotContain(mine.Data, review => review.ReviewText == "Not mine");
        Assert.Equal(older.CompanyName, Assert.Single(forOneCompany.Data!).CompanyName);
    }

    [Fact]
    public async Task ReviewHiddenByAModerator_StillCountsAsTheCandidatesOneReview()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (candidate, resume) = await MatchTestData.CreateCandidateAsync(fx, "lan@example.com");
        var company = await MatchTestData.CreateCompanyAsync(fx);
        await MatchTestData.ApplyToCompanyAsync(fx, candidate, resume, company.Id);
        fx.Db.Reviews.Add(new Review { CompanyProfileId = company.Id, CandidateId = candidate.Id, RatingScore = 1, IsDeleted = true });
        await fx.Db.SaveChangesAsync();

        var again = await CreateService(fx).CreateReviewAsync(
            candidate.UserId, company.Id, new CreateReviewRequest { RatingScore = 5 });

        Assert.Equal(ServiceErrorType.Conflict, again.ErrorType);
    }

    private static async Task<(string OwnerUserId, string OtherUserId, Review Review)> SeedReviewAsync(TestFixture fx, bool hidden = false)
    {
        var (candidate, _) = await MatchTestData.CreateCandidateAsync(fx, "lan@example.com");
        var (other, _) = await MatchTestData.CreateCandidateAsync(fx, "minh@example.com");
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var review = new Review
        {
            CompanyProfileId = company.Id,
            CandidateId = candidate.Id,
            RatingScore = 3,
            ReviewText = "Okay",
            IsDeleted = hidden
        };
        fx.Db.Reviews.Add(review);
        await fx.Db.SaveChangesAsync();
        fx.Db.ChangeTracker.Clear();
        return (candidate.UserId, other.UserId, review);
    }

    [Fact]
    public async Task UpdateMyReview_OwnVisibleReview_ChangesRatingAndText()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (ownerId, _, review) = await SeedReviewAsync(fx);

        var result = await CreateService(fx).UpdateMyReviewAsync(
            ownerId, review.Id, new CreateReviewRequest { RatingScore = 5, ReviewText = "  Great now  " });

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal(5, result.Data!.RatingScore);
        Assert.Equal("Great now", result.Data.ReviewText);
        var stored = await fx.Db.Reviews.AsNoTracking().SingleAsync(row => row.Id == review.Id);
        Assert.Equal((5, "Great now"), (stored.RatingScore, stored.ReviewText));
    }

    [Fact]
    public async Task UpdateMyReview_RejectsInvalidRatingAndLongText()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (ownerId, _, review) = await SeedReviewAsync(fx);
        var service = CreateService(fx);

        var badRating = await service.UpdateMyReviewAsync(ownerId, review.Id, new CreateReviewRequest { RatingScore = 0 });
        var longText = await service.UpdateMyReviewAsync(ownerId, review.Id,
            new CreateReviewRequest { RatingScore = 4, ReviewText = new string('a', 2001) });

        Assert.Equal(ServiceErrorType.Validation, badRating.ErrorType);
        Assert.Equal(ServiceErrorType.Validation, longText.ErrorType);
        var stored = await fx.Db.Reviews.AsNoTracking().SingleAsync(row => row.Id == review.Id);
        Assert.Equal((3, "Okay"), (stored.RatingScore, stored.ReviewText));
    }

    [Fact]
    public async Task UpdateMyReview_OtherUsersReview_NotFound()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (_, otherId, review) = await SeedReviewAsync(fx);

        var result = await CreateService(fx).UpdateMyReviewAsync(
            otherId, review.Id, new CreateReviewRequest { RatingScore = 1, ReviewText = "Hijack" });

        Assert.Equal(ServiceErrorType.NotFound, result.ErrorType);
        var stored = await fx.Db.Reviews.AsNoTracking().SingleAsync(row => row.Id == review.Id);
        Assert.Equal((3, "Okay"), (stored.RatingScore, stored.ReviewText));
    }

    [Fact]
    public async Task UpdateMyReview_HiddenReview_Conflict()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (ownerId, _, review) = await SeedReviewAsync(fx, hidden: true);

        var result = await CreateService(fx).UpdateMyReviewAsync(
            ownerId, review.Id, new CreateReviewRequest { RatingScore = 5 });

        Assert.Equal(ServiceErrorType.Conflict, result.ErrorType);
        Assert.Contains("hid this review", Assert.Single(result.Errors), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task UpdateAndDeleteMyReview_Anonymous_Unauthorized()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (_, _, review) = await SeedReviewAsync(fx);
        var service = CreateService(fx);

        Assert.Equal(ServiceErrorType.Unauthorized,
            (await service.UpdateMyReviewAsync(null, review.Id, new CreateReviewRequest { RatingScore = 4 })).ErrorType);
        Assert.Equal(ServiceErrorType.Unauthorized,
            (await service.DeleteMyReviewAsync(null, review.Id)).ErrorType);
    }

    [Fact]
    public async Task DeleteMyReview_OwnVisibleReview_RemovesIt()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (ownerId, _, review) = await SeedReviewAsync(fx);

        var result = await CreateService(fx).DeleteMyReviewAsync(ownerId, review.Id);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Empty(await fx.Db.Reviews.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task DeleteMyReview_ReportedReview_Conflict_KeepsReviewAndReports()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (ownerId, otherId, review) = await SeedReviewAsync(fx);
        fx.Db.ReviewReports.Add(new ReviewReport
        {
            ReviewId = review.Id,
            ReporterUserId = otherId,
            Reason = ReviewReportReason.Other,
            Details = "Spam"
        });
        await fx.Db.SaveChangesAsync();
        fx.Db.ChangeTracker.Clear();

        var result = await CreateService(fx).DeleteMyReviewAsync(ownerId, review.Id);

        Assert.Equal(ServiceErrorType.Conflict, result.ErrorType);
        Assert.Contains("moderation reports", Assert.Single(result.Errors), StringComparison.OrdinalIgnoreCase);
        Assert.Single(await fx.Db.Reviews.AsNoTracking().ToListAsync());
        Assert.Single(await fx.Db.ReviewReports.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task DeleteMyReview_OtherUsersReview_NotFound_AndHiddenReview_Conflict()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (ownerId, otherId, review) = await SeedReviewAsync(fx);
        var service = CreateService(fx);

        Assert.Equal(ServiceErrorType.NotFound, (await service.DeleteMyReviewAsync(otherId, review.Id)).ErrorType);
        Assert.Single(await fx.Db.Reviews.AsNoTracking().ToListAsync());

        var tracked = await fx.Db.Reviews.SingleAsync(row => row.Id == review.Id);
        tracked.IsDeleted = true;
        await fx.Db.SaveChangesAsync();
        fx.Db.ChangeTracker.Clear();
        Assert.Equal(ServiceErrorType.Conflict, (await service.DeleteMyReviewAsync(ownerId, review.Id)).ErrorType);
        Assert.Contains(await fx.Db.Reviews.AsNoTracking().ToListAsync(), row => row.Id == review.Id);
    }

    [Fact]
    public async Task Eligibility_HiddenExistingReview_ReasonSaysHiddenByModerator()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (ownerId, _, review) = await SeedReviewAsync(fx, hidden: true);

        var eligibility = await CreateService(fx).GetReviewEligibilityAsync(ownerId, review.CompanyProfileId);

        Assert.True(eligibility.Success, string.Join("; ", eligibility.Errors));
        Assert.False(eligibility.Data!.CanReview);
        Assert.Contains("hidden by a moderator", eligibility.Data.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(eligibility.Data.ExistingReview);
    }
}
