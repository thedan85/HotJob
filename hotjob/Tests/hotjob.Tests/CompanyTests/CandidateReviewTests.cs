using System.Data.Common;
using hotjob.Data;
using hotjob.DTOs.Company;
using hotjob.Models;
using hotjob.Models.Users;
using hotjob.Repositories.Company;
using hotjob.Services.Common;
using hotjob.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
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
        var firstApplication = await MatchTestData.ApplyToCompanyAsync(fx, candidate, resume, first.Id);
        var secondApplication = await MatchTestData.ApplyToCompanyAsync(fx, candidate, resume, second.Id);
        firstApplication.CurrentStatus = hotjob.Models.Application.ApplicationStatus.Viewed;
        secondApplication.CurrentStatus = hotjob.Models.Application.ApplicationStatus.Viewed;
        await fx.Db.SaveChangesAsync();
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
    [InlineData(hotjob.Models.Application.ApplicationStatus.Viewed)]
    [InlineData(hotjob.Models.Application.ApplicationStatus.Shortlisted)]
    [InlineData(hotjob.Models.Application.ApplicationStatus.Interviewing)]
    [InlineData(hotjob.Models.Application.ApplicationStatus.Offered)]
    [InlineData(hotjob.Models.Application.ApplicationStatus.Rejected)]
    public async Task MeaningfulApplication_MakesTheCandidateEligible(hotjob.Models.Application.ApplicationStatus status)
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

    [Theory]
    [InlineData(hotjob.Models.Application.ApplicationStatus.Pending)]
    [InlineData(hotjob.Models.Application.ApplicationStatus.Withdrawn)]
    public async Task PendingOrWithdrawnApplication_DoesNotMakeTheCandidateEligible(hotjob.Models.Application.ApplicationStatus status)
    {
        await using var fx = await TestFixture.CreateAsync();
        var (candidate, resume) = await MatchTestData.CreateCandidateAsync(fx, "lan@example.com");
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var job = await MatchTestData.CreateJobAsync(fx, company.Id, []);
        await MatchTestData.CreateApplicationAsync(fx, job, resume, candidate, status);
        var service = CreateService(fx);

        var eligibility = await service.GetReviewEligibilityAsync(candidate.UserId, company.Id);
        var created = await service.CreateReviewAsync(
            candidate.UserId, company.Id, new CreateReviewRequest { RatingScore = 4 });

        Assert.False(eligibility.Data!.CanReview);
        Assert.Contains("applying", eligibility.Data.Reason);
        Assert.Equal(ServiceErrorType.Validation, created.ErrorType);
        Assert.Empty(await fx.Db.Reviews.ToListAsync());
    }

    [Fact]
    public async Task InsiderEmployer_IsNotEligibleToReviewOwnCompany()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (candidate, resume) = await MatchTestData.CreateCandidateAsync(fx, "lan@example.com");
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var job = await MatchTestData.CreateJobAsync(fx, company.Id, []);
        await MatchTestData.CreateApplicationAsync(fx, job, resume, candidate, hotjob.Models.Application.ApplicationStatus.Viewed);
        fx.Db.Employers.Add(new Employer
        {
            UserId = candidate.UserId,
            CompanyProfileId = company.Id,
            FullName = candidate.FullName,
            MembershipStatus = MembershipStatus.Active
        });
        await fx.Db.SaveChangesAsync();
        var service = CreateService(fx);

        var eligibility = await service.GetReviewEligibilityAsync(candidate.UserId, company.Id);
        var created = await service.CreateReviewAsync(
            candidate.UserId, company.Id, new CreateReviewRequest { RatingScore = 5 });

        Assert.False(eligibility.Data!.CanReview);
        Assert.Contains("own company", eligibility.Data.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(ServiceErrorType.Validation, created.ErrorType);
        Assert.Contains("own company", Assert.Single(created.Errors), StringComparison.OrdinalIgnoreCase);
        Assert.Empty(await fx.Db.Reviews.ToListAsync());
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
            new Review { CompanyProfileId = older.Id, CandidateId = lan.Id, RatingScore = 2, CreatedAt = DateTime.UtcNow.AddDays(-3), IsDeleted = true, DeletionReason = "Abusive language" },
            new Review { CompanyProfileId = newer.Id, CandidateId = lan.Id, RatingScore = 5, ReviewText = "Great", CreatedAt = DateTime.UtcNow },
            new Review { CompanyProfileId = newer.Id, CandidateId = minh.Id, RatingScore = 1, ReviewText = "Not mine" });
        await fx.Db.SaveChangesAsync();
        var service = CreateService(fx);

        var mine = await service.GetMyReviewsAsync(lan.UserId);
        var forOneCompany = await service.GetMyReviewsAsync(lan.UserId, older.Id);

        Assert.True(mine.Success);
        Assert.Equal(new[] { newer.Id, older.Id }, mine.Data!.Select(review => review.CompanyId));
        Assert.Equal(new[] { false, true }, mine.Data.Select(review => review.IsHidden));
        Assert.Equal(new string?[] { null, "Abusive language" }, mine.Data.Select(review => review.DeletionReason));
        Assert.DoesNotContain(mine.Data, review => review.ReviewText == "Not mine");
        Assert.Equal(older.CompanyName, Assert.Single(forOneCompany.Data!).CompanyName);
    }

    [Fact]
    public async Task ReviewHiddenByAModerator_CanBeResubmittedOnTheSameRow()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (candidate, resume) = await MatchTestData.CreateCandidateAsync(fx, "lan@example.com");
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var application = await MatchTestData.ApplyToCompanyAsync(fx, candidate, resume, company.Id);
        application.CurrentStatus = hotjob.Models.Application.ApplicationStatus.Viewed;
        await fx.Db.SaveChangesAsync();
        fx.Db.ChangeTracker.Clear();
        var hidden = new Review
        {
            CompanyProfileId = company.Id,
            CandidateId = candidate.Id,
            RatingScore = 1,
            IsDeleted = true,
            DeletedAt = DateTime.UtcNow,
            DeletionReason = "Spam"
        };
        fx.Db.Reviews.Add(hidden);
        await fx.Db.SaveChangesAsync();
        fx.Db.ChangeTracker.Clear();

        var again = await CreateService(fx).CreateReviewAsync(
            candidate.UserId, company.Id, new CreateReviewRequest { RatingScore = 5, ReviewText = "Revised" });

        Assert.True(again.Success, string.Join("; ", again.Errors));
        var stored = Assert.Single(await fx.Db.Reviews.AsNoTracking().ToListAsync());
        Assert.Equal(hidden.Id, stored.Id);
        Assert.False(stored.IsDeleted);
        Assert.Null(stored.DeletedAt);
        Assert.Null(stored.DeletionReason);
        Assert.Equal((5, "Revised"), (stored.RatingScore, stored.ReviewText));
    }

    private static async Task<(string OwnerUserId, string OtherUserId, Review Review)> SeedReviewAsync(TestFixture fx, bool hidden = false)
    {
        var (candidate, resume) = await MatchTestData.CreateCandidateAsync(fx, "lan@example.com");
        var (other, _) = await MatchTestData.CreateCandidateAsync(fx, "minh@example.com");
        var company = await MatchTestData.CreateCompanyAsync(fx);
        // Qualifying application: UpdateMyReview rechecks the create-time gates.
        var application = await MatchTestData.ApplyToCompanyAsync(fx, candidate, resume, company.Id);
        application.CurrentStatus = hotjob.Models.Application.ApplicationStatus.Viewed;
        await fx.Db.SaveChangesAsync();
        fx.Db.ChangeTracker.Clear();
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
    public async Task UpdateMyReview_HiddenReview_CanBeRevisedAndResubmitted()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (ownerId, _, review) = await SeedReviewAsync(fx, hidden: true);
        var tracked = await fx.Db.Reviews.SingleAsync(row => row.Id == review.Id);
        tracked.DeletedAt = DateTime.UtcNow;
        tracked.DeletionReason = "Spam";
        await fx.Db.SaveChangesAsync();
        fx.Db.ChangeTracker.Clear();

        var result = await CreateService(fx).UpdateMyReviewAsync(
            ownerId, review.Id, new CreateReviewRequest { RatingScore = 5, ReviewText = "Fixed" });

        Assert.True(result.Success, string.Join("; ", result.Errors));
        var stored = await fx.Db.Reviews.AsNoTracking().SingleAsync(row => row.Id == review.Id);
        Assert.False(stored.IsDeleted);
        Assert.Null(stored.DeletedAt);
        Assert.Null(stored.DeletionReason);
        Assert.Equal((5, "Fixed"), (stored.RatingScore, stored.ReviewText));
    }

    [Fact]
    public async Task UpdateMyReview_WithPendingReport_IsFrozenUntilReportResolved()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (ownerId, otherId, review) = await SeedReviewAsync(fx);
        var report = new ReviewReport
        {
            ReviewId = review.Id,
            ReporterUserId = otherId,
            Reason = ReviewReportReason.Spam,
            Status = ReviewReportStatus.Pending
        };
        fx.Db.ReviewReports.Add(report);
        await fx.Db.SaveChangesAsync();
        fx.Db.ChangeTracker.Clear();
        var service = CreateService(fx);

        var frozen = await service.UpdateMyReviewAsync(
            ownerId, review.Id, new CreateReviewRequest { RatingScore = 5 });
        Assert.Equal(ServiceErrorType.Conflict, frozen.ErrorType);
        Assert.Contains("pending reports", Assert.Single(frozen.Errors), StringComparison.OrdinalIgnoreCase);

        var trackedReport = await fx.Db.ReviewReports.SingleAsync(row => row.Id == report.Id);
        trackedReport.Status = ReviewReportStatus.Dismissed;
        await fx.Db.SaveChangesAsync();
        fx.Db.ChangeTracker.Clear();

        var allowed = await service.UpdateMyReviewAsync(
            ownerId, review.Id, new CreateReviewRequest { RatingScore = 5 });
        Assert.True(allowed.Success, string.Join("; ", allowed.Errors));
    }

    [Fact]
    public async Task UpdateAndCreate_HiddenReviewWithPendingReport_AreFrozenToo()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (ownerId, otherId, review) = await SeedReviewAsync(fx, hidden: true);
        fx.Db.ReviewReports.Add(new ReviewReport
        {
            ReviewId = review.Id,
            ReporterUserId = otherId,
            Reason = ReviewReportReason.Spam,
            Status = ReviewReportStatus.Pending
        });
        await fx.Db.SaveChangesAsync();
        fx.Db.ChangeTracker.Clear();
        var service = CreateService(fx);

        var update = await service.UpdateMyReviewAsync(
            ownerId, review.Id, new CreateReviewRequest { RatingScore = 4, ReviewText = "Cleaned up" });
        var create = await service.CreateReviewAsync(
            ownerId, review.CompanyProfileId, new CreateReviewRequest { RatingScore = 4, ReviewText = "Cleaned up" });

        Assert.Equal(ServiceErrorType.Conflict, update.ErrorType);
        Assert.Equal(ServiceErrorType.Conflict, create.ErrorType);
        var stored = await fx.Db.Reviews.AsNoTracking().SingleAsync();
        Assert.True(stored.IsDeleted);
        Assert.Equal(3, stored.RatingScore);
    }

    [Fact]
    public async Task HiddenReviewResubmit_WithoutQualifyingApplication_IsValidation()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (candidate, resume) = await MatchTestData.CreateCandidateAsync(fx, "lan@example.com");
        var company = await MatchTestData.CreateCompanyAsync(fx);
        // Bare Pending application: never reached the company, does not qualify.
        await MatchTestData.ApplyToCompanyAsync(fx, candidate, resume, company.Id);
        var hidden = new Review { CompanyProfileId = company.Id, CandidateId = candidate.Id, RatingScore = 1, IsDeleted = true, DeletionReason = "Spam" };
        fx.Db.Reviews.Add(hidden);
        await fx.Db.SaveChangesAsync();
        fx.Db.ChangeTracker.Clear();
        var service = CreateService(fx);

        var create = await service.CreateReviewAsync(
            candidate.UserId, company.Id, new CreateReviewRequest { RatingScore = 5 });
        var update = await service.UpdateMyReviewAsync(
            candidate.UserId, hidden.Id, new CreateReviewRequest { RatingScore = 5 });

        Assert.Equal(ServiceErrorType.Validation, create.ErrorType);
        Assert.Equal(ServiceErrorType.Validation, update.ErrorType);
        var eligibility = await service.GetReviewEligibilityAsync(candidate.UserId, company.Id);
        Assert.False(eligibility.Data!.CanReview);
        Assert.True((await fx.Db.Reviews.AsNoTracking().SingleAsync()).IsDeleted);
    }

    [Fact]
    public async Task HiddenReviewResubmit_ByInsiderEmployer_IsValidation()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (ownerId, _, review) = await SeedReviewAsync(fx, hidden: true);
        fx.Db.Employers.Add(new Employer
        {
            UserId = ownerId,
            CompanyProfileId = review.CompanyProfileId,
            FullName = "Insider",
            MembershipStatus = MembershipStatus.Active
        });
        await fx.Db.SaveChangesAsync();
        fx.Db.ChangeTracker.Clear();
        var service = CreateService(fx);

        var update = await service.UpdateMyReviewAsync(
            ownerId, review.Id, new CreateReviewRequest { RatingScore = 5 });
        var create = await service.CreateReviewAsync(
            ownerId, review.CompanyProfileId, new CreateReviewRequest { RatingScore = 5 });
        var eligibility = await service.GetReviewEligibilityAsync(ownerId, review.CompanyProfileId);

        Assert.Equal(ServiceErrorType.Validation, update.ErrorType);
        Assert.Equal(ServiceErrorType.Validation, create.ErrorType);
        Assert.False(eligibility.Data!.CanReview);
        Assert.Contains("own company", eligibility.Data.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.True((await fx.Db.Reviews.AsNoTracking().SingleAsync()).IsDeleted);
    }

    [Fact]
    public async Task UpdateMyReview_VisibleReview_EditableEvenAfterApplicationWithdrawn()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (ownerId, _, review) = await SeedReviewAsync(fx);
        var application = await fx.Db.Applications.SingleAsync();
        application.CurrentStatus = hotjob.Models.Application.ApplicationStatus.Withdrawn;
        await fx.Db.SaveChangesAsync();
        fx.Db.ChangeTracker.Clear();

        // Already-public review: ownership + freeze only, no qualifying gate.
        var result = await CreateService(fx).UpdateMyReviewAsync(
            ownerId, review.Id, new CreateReviewRequest { RatingScore = 5, ReviewText = "Still editable" });

        Assert.True(result.Success, string.Join("; ", result.Errors));
        var stored = await fx.Db.Reviews.AsNoTracking().SingleAsync(row => row.Id == review.Id);
        Assert.Equal((5, false), (stored.RatingScore, stored.IsDeleted));
    }

    /// <summary>Lands a Pending report from a second context just before the review UPDATE runs.</summary>
    private sealed class InsertPendingReportOnReviewUpdateInterceptor(string connectionString, int reviewId, string reporterUserId)
        : DbCommandInterceptor
    {
        private int done;
        public int Inserted;

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken)
        {
            if (command.CommandText.Contains("UPDATE", StringComparison.Ordinal)
                && command.CommandText.Contains("\"Reviews\"", StringComparison.Ordinal)
                && Interlocked.Exchange(ref done, 1) == 0)
            {
                await using var db2 = new ApplicationDbContext(
                    new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connectionString).Options);
                db2.ReviewReports.Add(new ReviewReport
                {
                    ReviewId = reviewId,
                    ReporterUserId = reporterUserId,
                    Reason = ReviewReportReason.Spam,
                    Status = ReviewReportStatus.Pending
                });
                await db2.SaveChangesAsync(cancellationToken);
                Inserted++;
            }
            return result;
        }
    }

    [Fact]
    public async Task UpdateMyReview_PendingReportCommittedDuringWrite_BlocksHiddenResubmit()
    {
        var cs = $"Data Source=review-race-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        await using var fx = await TestFixture.CreateAsync(sqliteConnectionString: cs);
        var (ownerId, otherId, review) = await SeedReviewAsync(fx, hidden: true);
        fx.Db.ChangeTracker.Clear();

        var interceptor = new InsertPendingReportOnReviewUpdateInterceptor(cs, review.Id, otherId);
        await using var db2 = new ApplicationDbContext(
            new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(cs).AddInterceptors(interceptor).Options);
        var service = new global::hotjob.Services.Company.CompanyService(
            new CompanyRepository(db2), db2, TimeProvider.System,
            NullLogger<global::hotjob.Services.Company.CompanyService>.Instance);

        var result = await service.UpdateMyReviewAsync(
            ownerId, review.Id, new CreateReviewRequest { RatingScore = 5, ReviewText = "Sneak it back" });

        Assert.Equal(1, interceptor.Inserted);
        Assert.Equal(ServiceErrorType.Conflict, result.ErrorType);
        Assert.Contains("pending reports", Assert.Single(result.Errors), StringComparison.OrdinalIgnoreCase);
        var stored = await fx.Db.Reviews.AsNoTracking().SingleAsync(row => row.Id == review.Id);
        Assert.True(stored.IsDeleted);
        Assert.Equal(3, stored.RatingScore);
        Assert.Single(await fx.Db.ReviewReports.AsNoTracking().ToListAsync());
    }

    /// <summary>Mutates state from a second context just before the service's Reviews UPDATE runs;
    /// SuppressNoOp instead simulates MySQL reporting 0 changed rows for a matched no-op update.</summary>
    private sealed class MutateBeforeReviewUpdateInterceptor(
        string connectionString, string mode, int reviewId, int targetId, string userId)
        : DbCommandInterceptor
    {
        private int done;
        public int Mutations;

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken)
        {
            if (!command.CommandText.Contains("UPDATE", StringComparison.Ordinal)
                || !command.CommandText.Contains("\"Reviews\"", StringComparison.Ordinal)
                || Interlocked.Exchange(ref done, 1) != 0)
            {
                return result;
            }

            if (mode == "SuppressNoOp")
            {
                Mutations++;
                return InterceptionResult<int>.SuppressWithResult(0);
            }

            await using var db2 = new ApplicationDbContext(
                new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connectionString).Options);
            switch (mode)
            {
                case "Hide":
                {
                    var row = await db2.Reviews.SingleAsync(x => x.Id == reviewId, cancellationToken);
                    row.IsDeleted = true;
                    row.DeletedAt = DateTime.UtcNow;
                    row.DeletionReason = "Late hide";
                    break;
                }
                case "WithdrawApplication":
                {
                    var application = await db2.Applications.SingleAsync(x => x.Id == targetId, cancellationToken);
                    application.CurrentStatus = hotjob.Models.Application.ApplicationStatus.Withdrawn;
                    break;
                }
                case "InsertEmployer":
                    db2.Employers.Add(new Employer
                    {
                        UserId = userId,
                        CompanyProfileId = targetId,
                        FullName = "Late insider",
                        MembershipStatus = MembershipStatus.Active
                    });
                    break;
                case "ReassignCandidate":
                {
                    var row = await db2.Reviews.SingleAsync(x => x.Id == reviewId, cancellationToken);
                    row.CandidateId = targetId;
                    break;
                }
            }
            await db2.SaveChangesAsync(cancellationToken);
            Mutations++;
            return result;
        }
    }

    private static async Task<(ServiceResult<CompanyReviewDto> Result, int Mutations)> UpdateWithInterceptorAsync(
        string cs, MutateBeforeReviewUpdateInterceptor interceptor, string ownerId, int reviewId, CreateReviewRequest request)
    {
        await using var db2 = new ApplicationDbContext(
            new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(cs).AddInterceptors(interceptor).Options);
        var service = new global::hotjob.Services.Company.CompanyService(
            new CompanyRepository(db2), db2, TimeProvider.System,
            NullLogger<global::hotjob.Services.Company.CompanyService>.Instance);
        var result = await service.UpdateMyReviewAsync(ownerId, reviewId, request);
        return (result, interceptor.Mutations);
    }

    [Fact]
    public async Task UpdateMyReview_ModeratorHideLandingAfterSnapshot_DoesNotUnhide()
    {
        var cs = $"Data Source=review-hide-race-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        await using var fx = await TestFixture.CreateAsync(sqliteConnectionString: cs);
        var (ownerId, _, review) = await SeedReviewAsync(fx);
        fx.Db.ChangeTracker.Clear();

        var (result, mutations) = await UpdateWithInterceptorAsync(
            cs, new MutateBeforeReviewUpdateInterceptor(cs, "Hide", review.Id, 0, ownerId),
            ownerId, review.Id, new CreateReviewRequest { RatingScore = 5, ReviewText = "Hijacked edit" });

        Assert.Equal(1, mutations);
        Assert.Equal(ServiceErrorType.Conflict, result.ErrorType);
        var stored = await fx.Db.Reviews.AsNoTracking().SingleAsync(row => row.Id == review.Id);
        Assert.True(stored.IsDeleted);
        Assert.Equal(3, stored.RatingScore);
    }

    [Fact]
    public async Task UpdateMyReview_ApplicationWithdrawnAfterGate_DoesNotUnhideHiddenReview()
    {
        var cs = $"Data Source=review-withdraw-race-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        await using var fx = await TestFixture.CreateAsync(sqliteConnectionString: cs);
        var (ownerId, _, review) = await SeedReviewAsync(fx, hidden: true);
        var applicationId = await fx.Db.Applications.AsNoTracking().Select(a => a.Id).SingleAsync();
        fx.Db.ChangeTracker.Clear();

        var (result, mutations) = await UpdateWithInterceptorAsync(
            cs, new MutateBeforeReviewUpdateInterceptor(cs, "WithdrawApplication", review.Id, applicationId, ownerId),
            ownerId, review.Id, new CreateReviewRequest { RatingScore = 5 });

        Assert.Equal(1, mutations);
        Assert.Equal(ServiceErrorType.Validation, result.ErrorType);
        Assert.Contains("applying", Assert.Single(result.Errors));
        Assert.True((await fx.Db.Reviews.AsNoTracking().SingleAsync(row => row.Id == review.Id)).IsDeleted);
    }

    [Fact]
    public async Task UpdateMyReview_EmployerRowInsertedAfterGate_DoesNotUnhideHiddenReview()
    {
        var cs = $"Data Source=review-insider-race-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        await using var fx = await TestFixture.CreateAsync(sqliteConnectionString: cs);
        var (ownerId, _, review) = await SeedReviewAsync(fx, hidden: true);
        fx.Db.ChangeTracker.Clear();

        var (result, mutations) = await UpdateWithInterceptorAsync(
            cs, new MutateBeforeReviewUpdateInterceptor(cs, "InsertEmployer", review.Id, review.CompanyProfileId, ownerId),
            ownerId, review.Id, new CreateReviewRequest { RatingScore = 5 });

        Assert.Equal(1, mutations);
        Assert.Equal(ServiceErrorType.Validation, result.ErrorType);
        Assert.Contains("own company", Assert.Single(result.Errors), StringComparison.OrdinalIgnoreCase);
        Assert.True((await fx.Db.Reviews.AsNoTracking().SingleAsync(row => row.Id == review.Id)).IsDeleted);
    }

    [Fact]
    public async Task UpdateMyReview_VisibleNoOpEdit_ZeroChangedRowsStillSucceeds()
    {
        var cs = $"Data Source=review-noop-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        await using var fx = await TestFixture.CreateAsync(sqliteConnectionString: cs);
        var (ownerId, _, review) = await SeedReviewAsync(fx);
        fx.Db.ChangeTracker.Clear();

        // Same rating/text as stored: MySQL reports 0 changed rows, SQLite would report 1 matched.
        var (result, mutations) = await UpdateWithInterceptorAsync(
            cs, new MutateBeforeReviewUpdateInterceptor(cs, "SuppressNoOp", review.Id, 0, ownerId),
            ownerId, review.Id, new CreateReviewRequest { RatingScore = 3, ReviewText = "Okay" });

        Assert.Equal(1, mutations);
        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal((3, "Okay"), (result.Data!.RatingScore, result.Data.ReviewText));
        var stored = await fx.Db.Reviews.AsNoTracking().SingleAsync(row => row.Id == review.Id);
        Assert.Equal((3, "Okay", false), (stored.RatingScore, stored.ReviewText, stored.IsDeleted));
    }

    /// <summary>Suppresses the first Reviews UPDATE as a MySQL zero-changed no-op, then lands a
    /// Pending report from a second context just before the next ReviewReports-reading query
    /// (the folded no-op re-read) executes.</summary>
    private sealed class PendingBeforeFinalReReadInterceptor(string connectionString, int reviewId, string reporterUserId)
        : DbCommandInterceptor
    {
        private bool suppressed;
        private bool inserted;
        public int Stages;

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken)
        {
            if (!suppressed
                && command.CommandText.Contains("UPDATE", StringComparison.Ordinal)
                && command.CommandText.Contains("\"Reviews\"", StringComparison.Ordinal))
            {
                suppressed = true;
                Stages++;
                return ValueTask.FromResult(InterceptionResult<int>.SuppressWithResult(0));
            }
            return ValueTask.FromResult(result);
        }

        public override async ValueTask<InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<System.Data.Common.DbDataReader> result, CancellationToken cancellationToken)
        {
            if (suppressed && !inserted && command.CommandText.Contains("ReviewReports", StringComparison.Ordinal))
            {
                inserted = true;
                await using var db2 = new ApplicationDbContext(
                    new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connectionString).Options);
                db2.ReviewReports.Add(new ReviewReport
                {
                    ReviewId = reviewId,
                    ReporterUserId = reporterUserId,
                    Reason = ReviewReportReason.Spam,
                    Status = ReviewReportStatus.Pending
                });
                await db2.SaveChangesAsync(cancellationToken);
                Stages++;
            }
            return result;
        }
    }

    [Fact]
    public async Task UpdateMyReview_PendingReportLandingBeforeFinalReRead_BlocksNoOpSuccess()
    {
        var cs = $"Data Source=review-noop-race-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        await using var fx = await TestFixture.CreateAsync(sqliteConnectionString: cs);
        var (ownerId, otherId, review) = await SeedReviewAsync(fx);
        fx.Db.ChangeTracker.Clear();

        var interceptor = new PendingBeforeFinalReReadInterceptor(cs, review.Id, otherId);
        await using var db2 = new ApplicationDbContext(
            new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(cs).AddInterceptors(interceptor).Options);
        var service = new global::hotjob.Services.Company.CompanyService(
            new CompanyRepository(db2), db2, TimeProvider.System,
            NullLogger<global::hotjob.Services.Company.CompanyService>.Instance);

        var result = await service.UpdateMyReviewAsync(
            ownerId, review.Id, new CreateReviewRequest { RatingScore = 3, ReviewText = "Okay" });

        Assert.Equal(2, interceptor.Stages);
        Assert.Equal(ServiceErrorType.Conflict, result.ErrorType);
        Assert.Contains("pending reports", Assert.Single(result.Errors), StringComparison.OrdinalIgnoreCase);
        Assert.Single(await fx.Db.ReviewReports.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task UpdateMyReview_NoOpSuccess_ReloadsStaleTrackedCopySoLaterSaveCannotReplay()
    {
        var cs = $"Data Source=review-noop-tracked-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        await using var fx = await TestFixture.CreateAsync(sqliteConnectionString: cs);
        var (ownerId, _, review) = await SeedReviewAsync(fx);
        fx.Db.ChangeTracker.Clear();

        var suppressor = new MutateBeforeReviewUpdateInterceptor(cs, "SuppressNoOp", review.Id, 0, ownerId);
        await using var db2 = new ApplicationDbContext(
            new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(cs).AddInterceptors(suppressor).Options);
        // Caller-tracked copy carrying an unsaved stale edit.
        var tracked = await db2.Reviews.SingleAsync(row => row.Id == review.Id);
        tracked.RatingScore = 1;
        var service = new global::hotjob.Services.Company.CompanyService(
            new CompanyRepository(db2), db2, TimeProvider.System,
            NullLogger<global::hotjob.Services.Company.CompanyService>.Instance);

        var result = await service.UpdateMyReviewAsync(
            ownerId, review.Id, new CreateReviewRequest { RatingScore = 3, ReviewText = "Okay" });

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal(EntityState.Unchanged, db2.Entry(tracked).State);
        Assert.Equal(3, tracked.RatingScore);
        await db2.SaveChangesAsync();
        Assert.Equal(3, (await fx.Db.Reviews.AsNoTracking().SingleAsync(row => row.Id == review.Id)).RatingScore);
    }

    [Fact]
    public async Task UpdateMyReview_CandidateReassignedBeforeWrite_OwnershipScopeBlocksUpdate()
    {
        var cs = $"Data Source=review-owner-race-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        await using var fx = await TestFixture.CreateAsync(sqliteConnectionString: cs);
        var (ownerId, otherId, review) = await SeedReviewAsync(fx);
        var otherCandidateId = await fx.Db.Candidates.AsNoTracking().Where(c => c.UserId == otherId).Select(c => c.Id).SingleAsync();
        fx.Db.ChangeTracker.Clear();

        var (result, mutations) = await UpdateWithInterceptorAsync(
            cs, new MutateBeforeReviewUpdateInterceptor(cs, "ReassignCandidate", review.Id, otherCandidateId, ownerId),
            ownerId, review.Id, new CreateReviewRequest { RatingScore = 5 });

        Assert.Equal(1, mutations);
        Assert.Equal(ServiceErrorType.Conflict, result.ErrorType);
        var stored = await fx.Db.Reviews.AsNoTracking().SingleAsync(row => row.Id == review.Id);
        Assert.Equal(otherCandidateId, stored.CandidateId);
        Assert.Equal(3, stored.RatingScore);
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
        Assert.True(eligibility.Data!.CanReview);
        Assert.Contains("hidden by a moderator", eligibility.Data.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(eligibility.Data.ExistingReview);
    }

    [Fact]
    public async Task LockedAuthorsReview_ExcludedFromPublicRatingListAndEmployerStats()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (active, _) = await MatchTestData.CreateCandidateAsync(fx, "active@example.com");
        var (locked, _) = await MatchTestData.CreateCandidateAsync(fx, "locked@example.com");
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var boss = await MatchTestData.CreateEmployerAsync(fx, company.Id, "boss@example.com");
        fx.Db.Reviews.AddRange(
            new Review { CompanyProfileId = company.Id, CandidateId = active.Id, RatingScore = 5 },
            new Review { CompanyProfileId = company.Id, CandidateId = locked.Id, RatingScore = 1 });
        var lockedUser = await fx.Db.Users.SingleAsync(user => user.Id == locked.UserId);
        lockedUser.IsActive = false;
        await fx.Db.SaveChangesAsync();
        fx.Db.ChangeTracker.Clear();

        var service = CreateService(fx);
        var detail = await service.GetDetailAsync(company.Id);
        var reviews = await service.GetReviewsAsync(company.Id, 1);
        var list = await service.ListAsync(new CompanyListQuery());
        var stats = await new hotjob.Services.Employer.ReviewService(
            fx.Db, NullLogger<hotjob.Services.Employer.ReviewService>.Instance)
            .GetCompanyRatingStatsAsync(boss.UserId);

        Assert.Equal((5.0, 1), (detail.Data!.AverageRating, detail.Data.ReviewCount));
        Assert.Single(reviews.Data!.Items);
        var listed = Assert.Single(list.Data!.Items, item => item.Id == company.Id);
        Assert.Equal((5.0, 1), (listed.AverageRating, listed.ReviewCount));
        Assert.Equal(1, stats.Data!.TotalReviews);
        Assert.Equal(5.0, stats.Data.AverageRating);
    }
}
