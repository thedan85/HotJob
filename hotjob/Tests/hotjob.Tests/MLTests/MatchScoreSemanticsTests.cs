using System.Reflection;
using System.Security.Claims;
using hotjob.Components.Pages.Admin;
using hotjob.Data;
using hotjob.DTOs.Employer;
using hotjob.Models;
using hotjob.Models.Application;
using hotjob.Models.ML;
using hotjob.Models.Users;
using hotjob.Repositories.Employer;
using hotjob.Repositories.Job;
using hotjob.Services.Billing;
using hotjob.Services.Common;
using hotjob.Services.Employer;
using hotjob.Services.Job;
using hotjob.Services.JobAlerts;
using hotjob.Services.ML;
using hotjob.Services.Notifications;
using hotjob.Tests.Support;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace hotjob.Tests.MLTests;

/// <summary>
/// Final Task 5: the primary percentage is weighted skill coverage; the model's raw
/// prediction is a separate, optional Premium-only signal, and legacy persisted scores
/// are never used by any consumer until refreshed.
/// </summary>
public sealed class MatchScoreSemanticsTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 6, 9, 0, 0, TimeSpan.Zero);

    private static MatchScoreService CreateScoreService(
        TestFixture fx,
        TempModelDirectory temp,
        FakeTimeProvider clock,
        IMatchModelStore? store = null) =>
        new(
            fx.Db,
            store ?? temp.CreateStore(),
            new CandidatePremiumService(fx.Db, clock),
            Options.Create(temp.CreateOptions()),
            clock,
            NullLogger<MatchScoreService>.Instance);

    private static JobService CreateJobService(TestFixture fx) =>
        new(
            fx.Db,
            new JobPostingRepository(fx.Db),
            new EntitlementService(fx.Db, TimeProvider.System),
            new StubJobAlertService(),
            NullLogger<JobService>.Instance,
            TimeProvider.System);

    private static void Detach(TestFixture fx)
    {
        foreach (var entry in fx.Db.ChangeTracker.Entries().ToArray())
            entry.State = EntityState.Detached;
    }

    [Fact]
    public async Task FullCoverage_WithModelPrediction42_Persists100_AndExposes42Separately()
    {
        await using var fx = await TestFixture.CreateAsync();
        using var temp = new TempModelDirectory();
        var clock = new FakeTimeProvider(Start);
        var (candidate, resume) = await MatchTestData.CreateCandidateAsync(
            fx, "coverage-vs-model@example.com", ("C#", 5));
        candidate.PremiumUntil = clock.GetUtcNow().UtcDateTime.AddDays(30);
        await fx.Db.SaveChangesAsync();
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var csharp = await MatchTestData.GetOrCreateSkillAsync(fx, "C#");
        var job = await MatchTestData.CreateJobAsync(fx, company.Id, [(csharp.Id, 10)], experienceRequired: 1);
        var service = CreateScoreService(fx, temp, clock, new FakeMatchModelStore("v1", 0.42));

        var basic = await service.GetAsync(candidate.UserId, job.Id, resume.Id);
        Assert.True(basic.Success, string.Join("; ", basic.Errors));
        Assert.Equal(100, basic.Data!.MatchPercentage, 6);
        Assert.Equal(MatchScoreService.CoverageAlgorithm, basic.Data.AlgorithmUsed);

        var stored = await fx.Db.MatchScores.SingleAsync();
        Assert.Equal(100, stored.MatchPercentage, 6);
        Assert.Equal(MatchScoreService.CoverageAlgorithm, stored.AlgorithmUsed);

        var advanced = await service.GetAdvancedAsync(candidate.UserId, job.Id, resume.Id);
        Assert.True(advanced.Success, string.Join("; ", advanced.Errors));
        Assert.Equal(100, advanced.Data!.MatchPercentage, 6);
        Assert.Equal(42, advanced.Data.ModelPredictionScore!.Value, 6);
        Assert.Equal("v1", advanced.Data.ModelVersion);
    }

    [Fact]
    public async Task PartialCoverage_WithModelPrediction42_PersistsWeighted60()
    {
        await using var fx = await TestFixture.CreateAsync();
        using var temp = new TempModelDirectory();
        var clock = new FakeTimeProvider(Start);
        var (candidate, resume) = await MatchTestData.CreateCandidateAsync(
            fx, "partial-vs-model@example.com", ("C#", 2));
        candidate.PremiumUntil = clock.GetUtcNow().UtcDateTime.AddDays(30);
        await fx.Db.SaveChangesAsync();
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var csharp = await MatchTestData.GetOrCreateSkillAsync(fx, "C#");
        var sql = await MatchTestData.GetOrCreateSkillAsync(fx, "SQL");
        var job = await MatchTestData.CreateJobAsync(
            fx, company.Id, [(csharp.Id, 9), (sql.Id, 6)], experienceRequired: 3);
        var service = CreateScoreService(fx, temp, clock, new FakeMatchModelStore("v2", 0.42));

        var basic = await service.GetAsync(candidate.UserId, job.Id, resume.Id);
        var advanced = await service.GetAdvancedAsync(candidate.UserId, job.Id, resume.Id);

        Assert.Equal(60, basic.Data!.MatchPercentage, 6);
        Assert.Equal(MatchScoreService.CoverageAlgorithm, basic.Data.AlgorithmUsed);
        Assert.Equal(60, advanced.Data!.MatchPercentage, 6);
        Assert.Equal(42, advanced.Data.ModelPredictionScore!.Value, 6);
        Assert.Equal("v2", advanced.Data.ModelVersion);
    }

    [Fact]
    public async Task UnavailableModel_AdvancedScore_HasNoModelSignal()
    {
        await using var fx = await TestFixture.CreateAsync();
        using var temp = new TempModelDirectory();
        var clock = new FakeTimeProvider(Start);
        var (candidate, resume) = await MatchTestData.CreateCandidateAsync(
            fx, "no-model@example.com", ("C#", 5));
        candidate.PremiumUntil = clock.GetUtcNow().UtcDateTime.AddDays(30);
        await fx.Db.SaveChangesAsync();
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var csharp = await MatchTestData.GetOrCreateSkillAsync(fx, "C#");
        var job = await MatchTestData.CreateJobAsync(fx, company.Id, [(csharp.Id, 10)], experienceRequired: 1);
        var service = CreateScoreService(fx, temp, clock, new FakeMatchModelStore(null, 0.9));

        var basic = await service.GetAsync(candidate.UserId, job.Id, resume.Id);
        var advanced = await service.GetAdvancedAsync(candidate.UserId, job.Id, resume.Id);

        Assert.True(basic.Success, string.Join("; ", basic.Errors));
        Assert.Equal(100, basic.Data!.MatchPercentage, 6);
        Assert.True(advanced.Success, string.Join("; ", advanced.Errors));
        Assert.Null(advanced.Data!.ModelPredictionScore);
        Assert.Null(advanced.Data.ModelVersion);
    }

    [Fact]
    public async Task PremiumGate_StillHidesTheModelSignal_ForFreeCandidates()
    {
        await using var fx = await TestFixture.CreateAsync();
        using var temp = new TempModelDirectory();
        var clock = new FakeTimeProvider(Start);
        var (candidate, resume) = await MatchTestData.CreateCandidateAsync(
            fx, "free-model@example.com", ("C#", 5));
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var csharp = await MatchTestData.GetOrCreateSkillAsync(fx, "C#");
        var job = await MatchTestData.CreateJobAsync(fx, company.Id, [(csharp.Id, 10)], experienceRequired: 1);
        var service = CreateScoreService(fx, temp, clock, new FakeMatchModelStore("v1", 0.42));

        var advanced = await service.GetAdvancedAsync(candidate.UserId, job.Id, resume.Id);

        Assert.False(advanced.Success);
        Assert.Equal(ServiceErrorType.Unauthorized, advanced.ErrorType);
        Assert.Null(advanced.Data);
        Assert.Contains("Premium", advanced.Errors.Single());
    }

    [Theory]
    [InlineData("FastTreeBinary:v1", 42)]
    [InlineData("FastTreeBinary", 42)]
    [InlineData("weighted-rule", 1)]
    [InlineData("old-rule", 1)]
    [InlineData(null, 1)]
    public async Task LegacyPersistedScores_AreRefreshedByCandidateScorePaths(
        string? legacyMarker, double legacyPercentage)
    {
        await using var fx = await TestFixture.CreateAsync();
        using var temp = new TempModelDirectory();
        var clock = new FakeTimeProvider(Start);
        var email = $"legacy{Guid.NewGuid():N}@example.com";
        var (candidate, resume) = await MatchTestData.CreateCandidateAsync(fx, email, ("C#", 5));
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var csharp = await MatchTestData.GetOrCreateSkillAsync(fx, "C#");
        var job = await MatchTestData.CreateJobAsync(fx, company.Id, [(csharp.Id, 10)], experienceRequired: 1);
        fx.Db.MatchScores.Add(new MatchScore
        {
            JobPostingId = job.Id,
            ResumeId = resume.Id,
            MatchPercentage = legacyPercentage,
            AlgorithmUsed = legacyMarker,
            CalculatedAt = Start.UtcDateTime.AddDays(-1)
        });
        await fx.Db.SaveChangesAsync();
        var service = CreateScoreService(fx, temp, clock);

        var detail = await service.GetAsync(candidate.UserId, job.Id, resume.Id);
        var badges = await service.GetStoredForJobsAsync(candidate.UserId, [job.Id]);
        var stored = await fx.Db.MatchScores.SingleAsync();

        Assert.Equal(100, detail.Data!.MatchPercentage, 6);
        Assert.Equal(MatchScoreService.CoverageAlgorithm, detail.Data.AlgorithmUsed);
        Assert.Equal(100, badges.Data![job.Id], 6);
        Assert.Equal(100, stored.MatchPercentage, 6);
        Assert.Equal(MatchScoreService.CoverageAlgorithm, stored.AlgorithmUsed);
    }

    [Fact]
    public async Task CurrentCoverageScores_AreReusedByBothCandidateScorePaths()
    {
        await using var fx = await TestFixture.CreateAsync();
        using var temp = new TempModelDirectory();
        var clock = new FakeTimeProvider(Start);
        var (candidate, resume) = await MatchTestData.CreateCandidateAsync(
            fx, "current-cache@example.com", ("C#", 5));
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var csharp = await MatchTestData.GetOrCreateSkillAsync(fx, "C#");
        var job = await MatchTestData.CreateJobAsync(fx, company.Id, [(csharp.Id, 10)], experienceRequired: 1);
        fx.Db.MatchScores.Add(new MatchScore
        {
            JobPostingId = job.Id,
            ResumeId = resume.Id,
            MatchPercentage = 100,
            AlgorithmUsed = MatchScoreService.CoverageAlgorithm,
            CalculatedAt = Start.UtcDateTime.AddDays(-1)
        });
        await fx.Db.SaveChangesAsync();
        var service = CreateScoreService(fx, temp, clock, new FakeMatchModelStore("v1", 0.42));

        var detail = await service.GetAsync(candidate.UserId, job.Id, resume.Id);
        var badges = await service.GetStoredForJobsAsync(candidate.UserId, [job.Id]);
        var stored = await fx.Db.MatchScores.SingleAsync();

        Assert.Equal(100, detail.Data!.MatchPercentage, 6);
        Assert.Equal(Start.UtcDateTime.AddDays(-1), detail.Data.CalculatedAt);
        Assert.Equal(100, badges.Data![job.Id], 6);
        Assert.Equal(Start.UtcDateTime.AddDays(-1), stored.CalculatedAt);
        Assert.Equal(100, stored.MatchPercentage, 6);
    }

    [Fact]
    public async Task RecommendationProjection_IgnoresLegacyScores_ForDisplayAndSorting()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (candidate, resume) = await MatchTestData.CreateCandidateAsync(
            fx, "recommend-legacy@example.com", ("C#", 2));
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var csharp = await MatchTestData.GetOrCreateSkillAsync(fx, "C#");
        var stale = await MatchTestData.CreateJobAsync(
            fx, company.Id, [(csharp.Id, 10)], title: "Stale", experienceRequired: 1);
        var fresh = await MatchTestData.CreateJobAsync(
            fx, company.Id, [(csharp.Id, 10)], title: "Fresh", experienceRequired: 1);
        fx.Db.MatchScores.AddRange(
            new MatchScore
            {
                JobPostingId = stale.Id,
                ResumeId = resume.Id,
                MatchPercentage = 100,
                AlgorithmUsed = "FastTreeBinary:v1"
            },
            new MatchScore
            {
                JobPostingId = fresh.Id,
                ResumeId = resume.Id,
                MatchPercentage = 40,
                AlgorithmUsed = MatchScoreService.CoverageAlgorithm
            });
        await fx.Db.SaveChangesAsync();
        Detach(fx);

        var staleOnly = await CreateJobService(fx).GetJobsMatchingResumeAsync(
            candidate.UserId, resume.Id, null, null, 1, 1, 20);
        var item = Assert.Single(staleOnly.Data!.Items, row => row.Title == "Stale");
        Assert.Null(item.MatchPercentage);

        var refreshed = await fx.Db.MatchScores.SingleAsync(row => row.JobPostingId == stale.Id);
        refreshed.AlgorithmUsed = MatchScoreService.CoverageAlgorithm;
        refreshed.MatchPercentage = 100;
        await fx.Db.SaveChangesAsync();
        Detach(fx);

        var all = await CreateJobService(fx).GetJobsMatchingResumeAsync(
            candidate.UserId, resume.Id, null, null, 1, 1, 20);
        Assert.Equal("Stale", all.Data!.Items[0].Title);
        Assert.Equal(100, all.Data.Items[0].MatchPercentage!.Value, 6);
        Assert.Equal("Fresh", all.Data.Items[1].Title);
        Assert.Equal(40, all.Data.Items[1].MatchPercentage!.Value, 6);
    }

    [Fact]
    public async Task EmployerFilterAndSort_RefreshLegacyScores_ToRealCoverage()
    {
        // D2: employer match filtering/sorting must not trust a legacy-marked
        // row (or sink/drop the applicant for lacking a current one) — it
        // recomputes real coverage first, like the candidate-side paths. The
        // legacy applicant's resume covers the job's only skill, so the
        // refreshed percentage is 100, not the stored legacy 90.
        await using var fx = await TestFixture.CreateAsync();
        using var temp = new TempModelDirectory();
        var clock = new FakeTimeProvider(Start);
        var owner = await fx.SeedUserAsync("task5-hr@example.com", "Str0ng!Pass1", AppRoles.Employer);
        var company = await MatchTestData.CreateCompanyAsync(fx);
        fx.Db.Employers.Add(new Employer
        {
            UserId = owner.Id,
            CompanyProfileId = company.Id,
            FullName = "HR",
            IsOwner = true,
            MembershipStatus = MembershipStatus.Active
        });
        await fx.Db.SaveChangesAsync();

        var (legacyApp, _, legacyJob) = await SeedApplicationAsync(fx, company, "task5-legacy@example.com", "Legacy");
        var (currentApp, _, currentJob) = await SeedApplicationAsync(fx, company, "task5-current@example.com", "Current");
        var resumes = await fx.Db.Applications
            .AsNoTracking()
            .Where(row => row.Id == legacyApp || row.Id == currentApp)
            .ToDictionaryAsync(row => row.Id, row => row.ResumeId);
        fx.Db.MatchScores.AddRange(
            new MatchScore
            {
                JobPostingId = legacyJob,
                ResumeId = resumes[legacyApp],
                MatchPercentage = 90,
                AlgorithmUsed = "FastTreeBinary:v1"
            },
            new MatchScore
            {
                JobPostingId = currentJob,
                ResumeId = resumes[currentApp],
                MatchPercentage = 40,
                AlgorithmUsed = MatchScoreService.CoverageAlgorithm
            });
        await fx.Db.SaveChangesAsync();
        Detach(fx);

        var service = new ApplicantService(
            new ApplicantRepository(fx.Db), NullLogger<ApplicantService>.Instance, TimeProvider.System,
            matchScoreService: CreateScoreService(fx, temp, clock));
        var minMatch = await service.ListAsync(owner.Id, new ApplicantListQuery { MinMatch = 50 });
        var sorted = await service.ListAsync(owner.Id, new ApplicantListQuery { Sort = "match" });

        Assert.True(minMatch.Success, string.Join("; ", minMatch.Errors));
        Assert.Equal(1, minMatch.Data!.TotalCount);
        Assert.Equal("Legacy", minMatch.Data.Items[0].CandidateFullName);
        Assert.Equal(100, minMatch.Data.Items[0].MatchPercentage!.Value, 6);
        Assert.True(sorted.Success, string.Join("; ", sorted.Errors));
        Assert.Equal("Legacy", sorted.Data!.Items[0].CandidateFullName);
        Assert.Equal(100, sorted.Data.Items[0].MatchPercentage!.Value, 6);
        Assert.Equal("Current", sorted.Data.Items[1].CandidateFullName);
        Assert.Equal(40, sorted.Data.Items[1].MatchPercentage!.Value, 6);
    }

    [Fact]
    public async Task JobAlerts_UseCoverageOnly_AndSaySkillCoverage()
    {
        await using var fx = await TestFixture.CreateAsync();
        using var temp = new TempModelDirectory();
        var clock = new FakeTimeProvider(Start);
        var full = await MatchTestData.CreateCandidateAsync(fx, "alert-full@example.com", ("C#", 3), ("SQL", 3));
        var partial = await MatchTestData.CreateCandidateAsync(fx, "alert-partial@example.com", ("C#", 3));
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var csharp = await MatchTestData.GetOrCreateSkillAsync(fx, "C#");
        var sql = await MatchTestData.GetOrCreateSkillAsync(fx, "SQL");
        var job = await MatchTestData.CreateJobAsync(
            fx, company.Id, [(csharp.Id, 10), (sql.Id, 10)], title: "Backend engineer");
        // A high model prediction must not make a 50%-coverage candidate alert-eligible.
        var service = new JobAlertService(
            fx.Db,
            CreateScoreService(fx, temp, clock, new FakeMatchModelStore("v1", 0.95)),
            Options.Create(new JobAlertsOptions { MinMatchPercent = 60 }),
            clock,
            NullLogger<JobAlertService>.Instance);

        var created = await service.NotifyForPublishedJobAsync(job.Id);
        var alerts = await fx.Db.Notifications.ToListAsync();
        var fullScore = await fx.Db.MatchScores.SingleAsync(row => row.ResumeId == full.Resume.Id);
        var partialScore = await fx.Db.MatchScores.SingleAsync(row => row.ResumeId == partial.Resume.Id);

        Assert.Equal(1, created);
        Assert.Equal(full.Candidate.UserId, alerts.Single().UserId);
        Assert.Contains("100%", alerts.Single().Content);
        Assert.Contains("skill coverage", alerts.Single().Content);
        Assert.Equal(100, fullScore.MatchPercentage, 6);
        Assert.Equal(MatchScoreService.CoverageAlgorithm, fullScore.AlgorithmUsed);
        Assert.Equal(50, partialScore.MatchPercentage, 6);
    }

    [Fact]
    public void UiCopy_UsesSkillCoverageAndDoesNotClaimCalibratedOfferProbability()
    {
        var detail = ReadSource("hotjob/Components/Pages/JobDetail.razor");
        var jobs = ReadSource("hotjob/Components/Pages/Jobs.razor");
        var recommended = ReadSource("hotjob/Components/Pages/RecommendedJobs.razor");
        var interviews = ReadSource("hotjob/Components/Pages/Employer/Interviews.razor");
        var adminModel = ReadSource("hotjob/Components/Pages/Admin/AdminModel.razor");

        Assert.Contains("skill coverage", detail, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("uncalibrated", detail, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("offer probability", detail, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("skill coverage", jobs, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("skill coverage", recommended, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("skill coverage", interviews, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("skill coverage", adminModel, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("offer probability", adminModel, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("not the model", adminModel, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<(int ApplicationId, int JobId, int ResumeId)> SeedApplicationAsync(
        TestFixture fx, CompanyProfile company, string email, string name)
    {
        var (candidate, resume) = await MatchTestData.CreateCandidateAsync(fx, email, ("C#", 1));
        candidate.FullName = name;
        var csharp = await MatchTestData.GetOrCreateSkillAsync(fx, "C#");
        var job = await MatchTestData.CreateJobAsync(fx, company.Id, [(csharp.Id, 10)], title: $"Role {name}");
        var application = await MatchTestData.CreateApplicationAsync(
            fx, job, resume, candidate, ApplicationStatus.Pending);
        return (application.Id, job.Id, resume.Id);
    }

    [Fact]
    public void DisplayedPercentages_AreFloored_NotRounded()
    {
        var jobs = ReadSource("hotjob/Components/Pages/Jobs.razor");
        var detail = ReadSource("hotjob/Components/Pages/JobDetail.razor");
        var recommended = ReadSource("hotjob/Components/Pages/RecommendedJobs.razor");
        var interviews = ReadSource("hotjob/Components/Pages/Employer/Interviews.razor");

        // 59.6% must display as 59%, matching the raw threshold comparisons (default 60).
        Assert.Contains("Math.Floor(match)", jobs);
        Assert.DoesNotContain("match.ToString(", jobs);
        Assert.Contains("Math.Floor(matchScore.MatchPercentage)", detail);
        Assert.DoesNotContain("matchScore.MatchPercentage.ToString(\"0\")", detail);
        Assert.Contains("Math.Floor(job.MatchPercentage.Value)", recommended);
        Assert.DoesNotContain("job.MatchPercentage.Value:0", recommended);
        Assert.Contains("Math.Floor(a.MatchPercentage.Value)", interviews);
        Assert.DoesNotContain("a.MatchPercentage.Value.ToString(\"0\")", interviews);

        // Badge classes and the alert notification share the same floored display
        // value (69.6 shows 69 and does not earn the 70+ badge), while eligibility
        // thresholds keep comparing the raw percentage.
        var alerts = ReadSource("hotjob/Services/JobAlerts/JobAlertService.cs");
        Assert.Contains("Math.Floor(score)", alerts);
        Assert.Contains("MatchBadgeClass(Math.Floor(match))", jobs);
        Assert.Contains("Math.Floor(job.MatchPercentage.Value) : null", recommended);
    }

    [Fact]
    public void AdminModel_KnownActiveLogWithoutServingModel_IsNotReportedActive()
    {
        var adminModel = ReadSource("hotjob/Components/Pages/Admin/AdminModel.razor");

        Assert.Contains("IsModelAvailable", adminModel);
        Assert.Contains("Not serving", adminModel);
    }

    // P7 (AdminModel half): the endpoint authorization gate must reject anonymous
    // and non-admin prerender requests before the component (and its training-log
    // load) executes. The component-type policy is the same one
    // AuthorizationMiddleware evaluates for the /admin/model endpoint.
    [Theory]
    [InlineData(null, false)]
    [InlineData(AppRoles.Candidate, false)]
    [InlineData(AppRoles.Employer, false)]
    [InlineData(AppRoles.Admin, true)]
    public async Task AdminModel_EndpointPolicy_OnlyAdminsPass(string? role, bool expected)
    {
        var authorizeData = typeof(AdminModel).GetCustomAttributes<AuthorizeAttribute>(inherit: true).ToList();
        Assert.Contains(authorizeData, attribute => attribute.Roles == AppRoles.Admin);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAuthorization();
        await using var provider = services.BuildServiceProvider();
        var policyProvider = provider.GetRequiredService<IAuthorizationPolicyProvider>();
        var authorizationService = provider.GetRequiredService<IAuthorizationService>();
        var policy = await AuthorizationPolicy.CombineAsync(policyProvider, authorizeData);
        Assert.NotNull(policy);

        var principal = role is null
            ? new ClaimsPrincipal(new ClaimsIdentity())
            : new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.Role, role)], "TestJwt"));
        var result = await authorizationService.AuthorizeAsync(principal, resource: null, policy!);
        Assert.Equal(expected, result.Succeeded);
    }

    [Fact]
    public void Docs_DescribeCoveragePrimarySemantics()
    {
        var spec = ReadSource("docs/specs/ml-matchscore.md");
        var synthetic = ReadSource("docs/ml-synthetic-training.md");

        Assert.Contains("skill-coverage:v1", spec);
        Assert.DoesNotContain("nhân 100 ra MatchPercentage", spec);
        Assert.DoesNotContain("AlgorithmUsed là FastTreeBinary", spec);
        Assert.DoesNotContain("Calculated with the trained ML model (FastTreeBinary)", synthetic);
        Assert.Contains("skill coverage", synthetic, StringComparison.OrdinalIgnoreCase);
    }

    private static string ReadSource(string relativePath)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "hotjob.slnx")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        return File.ReadAllText(Path.Combine(directory.FullName, relativePath));
    }
}
