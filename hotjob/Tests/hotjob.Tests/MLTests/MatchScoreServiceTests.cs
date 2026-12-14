using hotjob.Data;
using hotjob.DTOs.Candidate;
using hotjob.DTOs.Job;
using hotjob.DTOs.ML;
using hotjob.Models.Application;
using hotjob.Models.Job;
using hotjob.Models.ML;
using hotjob.Repositories.Job;
using hotjob.Services.Billing;
using hotjob.Services.Candidate;
using hotjob.Services.Common;
using hotjob.Services.Job;
using hotjob.Services.ML;
using hotjob.Tests.Support;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.ML;
using Microsoft.ML.Data;
using Microsoft.ML.Trainers.FastTree;
using System.Reflection;

namespace hotjob.Tests.MLTests;

/// <summary>Cold-start scoring, staleness and safe fallbacks (contract D9).</summary>
public sealed class MatchScoreServiceTests
{
    private static readonly DateTimeOffset Start = new(2026, 10, 27, 9, 0, 0, TimeSpan.Zero);

    private static MatchScoreService CreateService(
        TestFixture fx,
        TempModelDirectory temp,
        FakeTimeProvider clock,
        IMatchModelStore? store = null,
        int minTrainingRecords = 50) =>
        new(
            fx.Db,
            store ?? temp.CreateStore(),
            new CandidatePremiumService(fx.Db, clock),
            Options.Create(temp.CreateOptions(minTrainingRecords)),
            clock,
            NullLogger<MatchScoreService>.Instance);

    private static ResumeService CreateResumeService(TestFixture fx, FakeTimeProvider clock) =>
        new(
            fx.Db,
            new CvFileStorage(
                Path.Combine(Path.GetTempPath(), "hotjob-cv-tests", Guid.NewGuid().ToString("N")),
                NullLogger<CvFileStorage>.Instance),
            clock,
            NullLogger<ResumeService>.Instance,
            new FakeResumeParserService());

    [Fact]
    public async Task ColdStart_UsesWeightedRule_AndPersistsOneScore()
    {
        await using var fx = await TestFixture.CreateAsync();
        using var temp = new TempModelDirectory();
        var clock = new FakeTimeProvider(Start);
        var (candidate, resume) = await MatchTestData.CreateCandidateAsync(fx, "cold@example.com", ("C#", 2));
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var csharp = await MatchTestData.GetOrCreateSkillAsync(fx, "C#");
        var sql = await MatchTestData.GetOrCreateSkillAsync(fx, "SQL");
        var job = await MatchTestData.CreateJobAsync(
            fx,
            company.Id,
            [(csharp.Id, 9), (sql.Id, 6)],
            experienceRequired: 3);

        var result = await CreateService(fx, temp, clock).GetAsync(candidate.UserId, job.Id, resume.Id);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.True(result.Data!.Available);
        Assert.Equal(60, result.Data.MatchPercentage, 6);
        Assert.Equal(MatchScoreService.CoverageAlgorithm, result.Data.AlgorithmUsed);
        Assert.Equal(clock.GetUtcNow().UtcDateTime, result.Data.CalculatedAt);

        var stored = await fx.Db.MatchScores.SingleAsync();
        Assert.Equal(job.Id, stored.JobPostingId);
        Assert.Equal(resume.Id, stored.ResumeId);
        Assert.Equal(60, stored.MatchPercentage, 6);
    }

    [Fact]
    public async Task PerSkillMinYears_ScoresPartialCreditInsteadOfFullPresence()
    {
        await using var fx = await TestFixture.CreateAsync();
        using var temp = new TempModelDirectory();
        var clock = new FakeTimeProvider(Start);
        var (candidate, resume) = await MatchTestData.CreateCandidateAsync(fx, "partial-years@example.com", ("React", 2));
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var react = await MatchTestData.GetOrCreateSkillAsync(fx, "React");
        var job = await MatchTestData.CreateJobAsync(
            fx,
            company.Id,
            [(react.Id, 10)],
            experienceRequired: 2,
            minYears: new Dictionary<int, int> { [react.Id] = 3 });

        var result = await CreateService(fx, temp, clock).GetAsync(candidate.UserId, job.Id, resume.Id);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal(66.667, result.Data!.MatchPercentage, 3);
        Assert.Equal(MatchScoreService.CoverageAlgorithm, result.Data.AlgorithmUsed);
    }

    [Fact]
    public async Task PerSkillMinYears_ExtraYearsDoNotScoreAboveFullWeight()
    {
        await using var fx = await TestFixture.CreateAsync();
        using var temp = new TempModelDirectory();
        var clock = new FakeTimeProvider(Start);
        var (candidate, resume) = await MatchTestData.CreateCandidateAsync(fx, "senior@example.com", ("React", 5));
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var react = await MatchTestData.GetOrCreateSkillAsync(fx, "React");
        var job = await MatchTestData.CreateJobAsync(
            fx,
            company.Id,
            [(react.Id, 10)],
            experienceRequired: 2,
            minYears: new Dictionary<int, int> { [react.Id] = 3 });

        var result = await CreateService(fx, temp, clock).GetAsync(candidate.UserId, job.Id, resume.Id);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal(100, result.Data!.MatchPercentage, 6);
    }

    [Fact]
    public async Task TwoResumes_GetDifferentScoresForTheSameJob()
    {
        await using var fx = await TestFixture.CreateAsync();
        using var temp = new TempModelDirectory();
        var clock = new FakeTimeProvider(Start);
        var (candidate, resume) = await MatchTestData.CreateCandidateAsync(fx, "two-cv@example.com", ("C#", 2));
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var csharp = await MatchTestData.GetOrCreateSkillAsync(fx, "C#");
        var sql = await MatchTestData.GetOrCreateSkillAsync(fx, "SQL");
        var job = await MatchTestData.CreateJobAsync(
            fx,
            company.Id,
            [(csharp.Id, 9), (sql.Id, 6)],
            experienceRequired: 3);

        var secondResume = new hotjob.Models.Resume.Resume
        {
            CandidateId = candidate.Id,
            Title = "Full stack CV",
            ResumeSkills =
            [
                new hotjob.Models.Resume.ResumeSkill { SkillId = csharp.Id, YearsOfExperience = 4 },
                new hotjob.Models.Resume.ResumeSkill { SkillId = sql.Id, YearsOfExperience = 4 }
            ]
        };
        fx.Db.Resumes.Add(secondResume);
        await fx.Db.SaveChangesAsync();

        var service = CreateService(fx, temp, clock);
        var first = await service.GetAsync(candidate.UserId, job.Id, resume.Id);
        var second = await service.GetAsync(candidate.UserId, job.Id, secondResume.Id);

        Assert.Equal(60, first.Data!.MatchPercentage, 6);
        Assert.Equal(100, second.Data!.MatchPercentage, 6);
        Assert.Equal(2, await fx.Db.MatchScores.CountAsync());
    }

    [Fact]
    public async Task JobWithoutSkills_HasNoScoreAndNoRow()
    {
        await using var fx = await TestFixture.CreateAsync();
        using var temp = new TempModelDirectory();
        var clock = new FakeTimeProvider(Start);
        var (candidate, resume) = await MatchTestData.CreateCandidateAsync(fx, "no-skills@example.com", ("C#", 2));
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var job = await MatchTestData.CreateJobAsync(fx, company.Id, []);

        var result = await CreateService(fx, temp, clock).GetAsync(candidate.UserId, job.Id, resume.Id);

        Assert.True(result.Success);
        Assert.False(result.Data!.Available);
        Assert.Contains("does not list any required skills", result.Data.Message);
        Assert.Equal(0, await fx.Db.MatchScores.CountAsync());
    }

    [Fact]
    public async Task ResumeSkillChange_InvalidatesAndRecomputesTheScore()
    {
        await using var fx = await TestFixture.CreateAsync();
        using var temp = new TempModelDirectory();
        var clock = new FakeTimeProvider(Start);
        var (candidate, resume) = await MatchTestData.CreateCandidateAsync(fx, "resume-change@example.com", ("C#", 2));
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var csharp = await MatchTestData.GetOrCreateSkillAsync(fx, "C#");
        var sql = await MatchTestData.GetOrCreateSkillAsync(fx, "SQL");
        var job = await MatchTestData.CreateJobAsync(
            fx,
            company.Id,
            [(csharp.Id, 9), (sql.Id, 6)],
            experienceRequired: 3);
        var service = CreateService(fx, temp, clock);

        var before = await service.GetAsync(candidate.UserId, job.Id, resume.Id);
        Assert.Equal(60, before.Data!.MatchPercentage, 6);

        clock.Advance(TimeSpan.FromMinutes(5));
        var update = await CreateResumeService(fx, clock).UpdateAsync(candidate.UserId, resume.Id, new ResumeInput
        {
            Title = "Primary CV",
            Skills =
            [
                new ResumeSkillInput { SkillId = csharp.Id, YearsOfExperience = 2 },
                new ResumeSkillInput { SkillId = sql.Id, YearsOfExperience = 3 }
            ]
        });
        Assert.True(update.Success, string.Join("; ", update.Errors));
        Assert.Equal(0, await fx.Db.MatchScores.CountAsync());

        var after = await service.GetAsync(candidate.UserId, job.Id, resume.Id);

        Assert.Equal(100, after.Data!.MatchPercentage, 6);
        Assert.Equal(clock.GetUtcNow().UtcDateTime, after.Data.CalculatedAt);
        Assert.True(after.Data.CalculatedAt > before.Data.CalculatedAt);
    }

    [Fact]
    public async Task JobSkillChange_InvalidatesAndRecomputesTheScore()
    {
        await using var fx = await TestFixture.CreateAsync();
        using var temp = new TempModelDirectory();
        var clock = new FakeTimeProvider(Start);
        var (candidate, resume) = await MatchTestData.CreateCandidateAsync(fx, "job-change@example.com", ("C#", 2));
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var employer = await MatchTestData.CreateEmployerAsync(fx, company.Id, "job-owner@example.com");
        var csharp = await MatchTestData.GetOrCreateSkillAsync(fx, "C#");
        var sql = await MatchTestData.GetOrCreateSkillAsync(fx, "SQL");
        var job = await MatchTestData.CreateJobAsync(
            fx,
            company.Id,
            [(csharp.Id, 10)],
            experienceRequired: 1);
        var service = CreateService(fx, temp, clock);

        var before = await service.GetAsync(candidate.UserId, job.Id, resume.Id);
        Assert.Equal(100, before.Data!.MatchPercentage, 6);

        clock.Advance(TimeSpan.FromMinutes(5));
        var jobService = new JobService(
            fx.Db,
            new JobPostingRepository(fx.Db),
            new EntitlementService(fx.Db, clock),
            new StubJobAlertService(),
            NullLogger<JobService>.Instance,
            clock);
        var assign = await jobService.AssignSkillsAsync(employer.UserId, job.Id, new AssignSkillsRequest
        {
            Skills = [new JobSkillInput { SkillId = sql.Id, ImportanceWeight = 10 }]
        });
        Assert.True(assign.Success, string.Join("; ", assign.Errors));
        Assert.Equal(0, await fx.Db.MatchScores.CountAsync());

        var after = await service.GetAsync(candidate.UserId, job.Id, resume.Id);

        Assert.Equal(0, after.Data!.MatchPercentage, 6);
        Assert.Equal(clock.GetUtcNow().UtcDateTime, after.Data.CalculatedAt);
    }

    [Fact]
    public async Task StoredScores_RefreshStaleRowsForListBadges()
    {
        await using var fx = await TestFixture.CreateAsync();
        using var temp = new TempModelDirectory();
        var clock = new FakeTimeProvider(Start);
        var (candidate, resume) = await MatchTestData.CreateCandidateAsync(fx, "stored@example.com", ("C#", 2));
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var csharp = await MatchTestData.GetOrCreateSkillAsync(fx, "C#");
        var job = await MatchTestData.CreateJobAsync(fx, company.Id, [(csharp.Id, 10)], experienceRequired: 1);
        fx.Db.MatchScores.Add(new MatchScore
        {
            JobPostingId = job.Id,
            ResumeId = resume.Id,
            MatchPercentage = 1,
            AlgorithmUsed = "old-rule",
            CalculatedAt = Start.UtcDateTime.AddDays(-1)
        });
        await fx.Db.SaveChangesAsync();

        var result = await CreateService(fx, temp, clock)
            .GetStoredForJobsAsync(candidate.UserId, [job.Id]);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal(100, result.Data![job.Id], 6);
        var stored = await fx.Db.MatchScores.SingleAsync();
        Assert.Equal(MatchScoreService.CoverageAlgorithm, stored.AlgorithmUsed);
        Assert.Equal(100, stored.MatchPercentage, 6);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingOrCorruptModel_FallsBackToWeightedRuleWithoutThrowing(bool corrupt)
    {
        await using var fx = await TestFixture.CreateAsync();
        using var temp = new TempModelDirectory();
        var clock = new FakeTimeProvider(Start);
        var (candidate, resume) = await MatchTestData.CreateCandidateAsync(fx, "bad-model@example.com", ("C#", 2));
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var csharp = await MatchTestData.GetOrCreateSkillAsync(fx, "C#");
        var job = await MatchTestData.CreateJobAsync(fx, company.Id, [(csharp.Id, 10)], experienceRequired: 1);

        if (corrupt)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(temp.ModelPath)!);
            await File.WriteAllTextAsync(temp.ModelPath, "this is not an ML.NET zip model");
        }

        fx.Db.ModelTrainingLogs.Add(new ModelTrainingLog
        {
            RecordCount = 50,
            AccuracyScore = 0.9,
            ModelFilePath = temp.ModelPath,
            TrainedAt = clock.GetUtcNow().UtcDateTime,
            IsActive = true
        });
        await fx.Db.SaveChangesAsync();

        var result = await CreateService(fx, temp, clock).GetAsync(candidate.UserId, job.Id, resume.Id);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal(MatchScoreService.CoverageAlgorithm, result.Data!.AlgorithmUsed);
        Assert.Equal(100, result.Data.MatchPercentage, 6);
    }

    [Fact]
    public async Task AdvancedBreakdown_IsGatedForFreeCandidates_AndOpenForPremium()
    {
        await using var fx = await TestFixture.CreateAsync();
        using var temp = new TempModelDirectory();
        var clock = new FakeTimeProvider(Start);
        var (candidate, resume) = await MatchTestData.CreateCandidateAsync(fx, "premium@example.com", ("C#", 1));
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var csharp = await MatchTestData.GetOrCreateSkillAsync(fx, "C#");
        var sql = await MatchTestData.GetOrCreateSkillAsync(fx, "SQL");
        var job = await MatchTestData.CreateJobAsync(
            fx,
            company.Id,
            [(csharp.Id, 9), (sql.Id, 6)],
            experienceRequired: 3);
        var service = CreateService(fx, temp, clock);

        var basic = await service.GetAsync(candidate.UserId, job.Id, resume.Id);
        Assert.True(basic.Success);

        var free = await service.GetAdvancedAsync(candidate.UserId, job.Id, resume.Id);
        Assert.False(free.Success);
        Assert.Equal(ServiceErrorType.Unauthorized, free.ErrorType);
        Assert.Null(free.Data);
        Assert.Contains("Premium", free.Errors.Single());

        candidate.PremiumUntil = clock.GetUtcNow().AddDays(30).UtcDateTime;
        await fx.Db.SaveChangesAsync();

        var premium = await service.GetAdvancedAsync(candidate.UserId, job.Id, resume.Id);

        Assert.True(premium.Success, string.Join("; ", premium.Errors));
        Assert.Equal(60, premium.Data!.MatchPercentage, 6);
        Assert.Contains(premium.Data.MatchedSkills, skill => skill.SkillName == "C#" && skill.ImportanceWeight == 9);
        Assert.Contains(premium.Data.MissingSkills, skill => skill.SkillName == "SQL" && skill.ImportanceWeight == 6);
        Assert.Equal(-2, premium.Data.ExperienceGap);
        Assert.False(premium.Data.HasAllRequired);
        Assert.NotEmpty(premium.Data.ImprovementHints);

        candidate.PremiumUntil = clock.GetUtcNow().AddMinutes(-1).UtcDateTime;
        await fx.Db.SaveChangesAsync();
        var expired = await service.GetAdvancedAsync(candidate.UserId, job.Id, resume.Id);

        Assert.False(expired.Success);
        Assert.Null(expired.Data);
    }

    [Fact]
    public async Task PremiumGate_IsScopedToTheSignedInCandidate()
    {
        await using var fx = await TestFixture.CreateAsync();
        using var temp = new TempModelDirectory();
        var clock = new FakeTimeProvider(Start);
        var (premiumCandidate, _) = await MatchTestData.CreateCandidateAsync(fx, "paid@example.com", ("C#", 1));
        var (freeCandidate, freeResume) = await MatchTestData.CreateCandidateAsync(fx, "freeloader@example.com", ("C#", 1));
        premiumCandidate.PremiumUntil = clock.GetUtcNow().AddDays(30).UtcDateTime;
        await fx.Db.SaveChangesAsync();
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var csharp = await MatchTestData.GetOrCreateSkillAsync(fx, "C#");
        var job = await MatchTestData.CreateJobAsync(fx, company.Id, [(csharp.Id, 10)], experienceRequired: 1);
        var service = CreateService(fx, temp, clock);

        var result = await service.GetAdvancedAsync(freeCandidate.UserId, job.Id, freeResume.Id);

        Assert.False(result.Success);
        Assert.Equal(ServiceErrorType.Unauthorized, result.ErrorType);
        Assert.Null(result.Data);
    }

    [Fact]
    public async Task ActiveModel_KeepsCoveragePrimary_AndExposes42OnlyInAdvanced()
    {
        await using var fx = await TestFixture.CreateAsync();
        using var temp = new TempModelDirectory();
        var clock = new FakeTimeProvider(Start);
        var (candidate, resume) = await MatchTestData.CreateCandidateAsync(fx, "model-score@example.com", ("C#", 5));
        candidate.PremiumUntil = clock.GetUtcNow().UtcDateTime.AddDays(30);
        await fx.Db.SaveChangesAsync();
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var csharp = await MatchTestData.GetOrCreateSkillAsync(fx, "C#");
        var job = await MatchTestData.CreateJobAsync(fx, company.Id, [(csharp.Id, 10)], experienceRequired: 1);
        var store = new FakeModelStore { ModelVersion = "v1", Probability = 0.42 };
        var service = CreateService(fx, temp, clock, store);

        var result = await service.GetAsync(candidate.UserId, job.Id, resume.Id);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal(100, result.Data!.MatchPercentage, 6);
        Assert.Equal(MatchScoreService.CoverageAlgorithm, result.Data.AlgorithmUsed);
        Assert.Equal(100, (await fx.Db.MatchScores.SingleAsync()).MatchPercentage, 6);

        var advanced = await service.GetAdvancedAsync(candidate.UserId, job.Id, resume.Id);
        Assert.True(advanced.Success, string.Join("; ", advanced.Errors));
        Assert.Equal(42, advanced.Data!.ModelPredictionScore!.Value, 6);
        Assert.Equal("v1", advanced.Data.ModelVersion);
    }

    [Fact]
    public async Task PromotedModelVersion_DoesNotChangeCoverageOrStoredScore()
    {
        await using var fx = await TestFixture.CreateAsync();
        using var temp = new TempModelDirectory();
        var clock = new FakeTimeProvider(Start);
        var (candidate, resume) = await MatchTestData.CreateCandidateAsync(fx, "model-version@example.com", ("C#", 5));
        candidate.PremiumUntil = clock.GetUtcNow().UtcDateTime.AddDays(30);
        await fx.Db.SaveChangesAsync();
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var csharp = await MatchTestData.GetOrCreateSkillAsync(fx, "C#");
        var job = await MatchTestData.CreateJobAsync(fx, company.Id, [(csharp.Id, 10)], experienceRequired: 1);
        var store = new FakeModelStore { ModelVersion = "v1", Probability = 0.42 };
        var service = CreateService(fx, temp, clock, store);

        var first = await service.GetAsync(candidate.UserId, job.Id, resume.Id);
        Assert.Equal(100, first.Data!.MatchPercentage, 6);

        store.ModelVersion = "v2";
        store.Probability = 0.77;
        clock.Advance(TimeSpan.FromMinutes(10));

        var second = await service.GetAsync(candidate.UserId, job.Id, resume.Id);
        Assert.Equal(100, second.Data!.MatchPercentage, 6);
        Assert.Equal(first.Data.CalculatedAt, second.Data.CalculatedAt);
        Assert.Equal(MatchScoreService.CoverageAlgorithm, second.Data.AlgorithmUsed);
        Assert.Equal(1, await fx.Db.MatchScores.CountAsync());

        var badges = await service.GetStoredForJobsAsync(candidate.UserId, [job.Id]);
        Assert.Equal(100, badges.Data![job.Id], 6);

        var advanced = await service.GetAdvancedAsync(candidate.UserId, job.Id, resume.Id);
        Assert.Equal(77, advanced.Data!.ModelPredictionScore!.Value, 6);
        Assert.Equal("v2", advanced.Data.ModelVersion);
    }

    [Fact]
    public async Task GetAsync_ForDraftJob_ReturnsUnavailableAndPersistsNoRow()
    {
        await using var fx = await TestFixture.CreateAsync();
        using var temp = new TempModelDirectory();
        var clock = new FakeTimeProvider(Start);
        var (candidate, resume) = await MatchTestData.CreateCandidateAsync(fx, "draft-job@example.com", ("C#", 2));
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var csharp = await MatchTestData.GetOrCreateSkillAsync(fx, "C#");
        var job = await MatchTestData.CreateJobAsync(
            fx, company.Id, [(csharp.Id, 10)], experienceRequired: 1, status: JobStatus.Draft);

        var result = await CreateService(fx, temp, clock).GetAsync(candidate.UserId, job.Id, resume.Id);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.False(result.Data!.Available);
        Assert.Equal(0, await fx.Db.MatchScores.CountAsync());
    }

    [Fact]
    public async Task GetAsync_CachedCoverageRowDisagreeingWithFreshSkills_UsesFreshPercentage()
    {
        await using var fx = await TestFixture.CreateAsync();
        using var temp = new TempModelDirectory();
        var clock = new FakeTimeProvider(Start);
        var (candidate, resume) = await MatchTestData.CreateCandidateAsync(fx, "stale-cache@example.com", ("C#", 2));
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var csharp = await MatchTestData.GetOrCreateSkillAsync(fx, "C#");
        var sql = await MatchTestData.GetOrCreateSkillAsync(fx, "SQL");
        var job = await MatchTestData.CreateJobAsync(
            fx, company.Id, [(csharp.Id, 9), (sql.Id, 6)], experienceRequired: 3);
        fx.Db.MatchScores.Add(new MatchScore
        {
            JobPostingId = job.Id,
            ResumeId = resume.Id,
            MatchPercentage = 90,
            AlgorithmUsed = MatchScoreService.CoverageAlgorithm,
            CalculatedAt = Start.UtcDateTime.AddDays(-1)
        });
        await fx.Db.SaveChangesAsync();

        var result = await CreateService(fx, temp, clock).GetAsync(candidate.UserId, job.Id, resume.Id);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal(60, result.Data!.MatchPercentage, 6);
        Assert.Equal(60, (await fx.Db.MatchScores.SingleAsync()).MatchPercentage, 6);
    }

    [Fact]
    public async Task GetAsync_DoesNotPredict_AndGetAdvancedPredictsOnce()
    {
        await using var fx = await TestFixture.CreateAsync();
        using var temp = new TempModelDirectory();
        var clock = new FakeTimeProvider(Start);
        var (candidate, resume) = await MatchTestData.CreateCandidateAsync(fx, "count-predict@example.com", ("C#", 5));
        candidate.PremiumUntil = clock.GetUtcNow().UtcDateTime.AddDays(30);
        await fx.Db.SaveChangesAsync();
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var csharp = await MatchTestData.GetOrCreateSkillAsync(fx, "C#");
        var job = await MatchTestData.CreateJobAsync(fx, company.Id, [(csharp.Id, 10)], experienceRequired: 1);
        var store = new FakeMatchModelStore("v1", 0.42);
        var service = CreateService(fx, temp, clock, store);

        var basic = await service.GetAsync(candidate.UserId, job.Id, resume.Id);
        Assert.True(basic.Success, string.Join("; ", basic.Errors));
        Assert.Equal(0, store.PredictCallCount);

        var advanced = await service.GetAdvancedAsync(candidate.UserId, job.Id, resume.Id);
        Assert.True(advanced.Success, string.Join("; ", advanced.Errors));
        Assert.Equal(1, store.PredictCallCount);
        Assert.Equal(42, advanced.Data!.ModelPredictionScore!.Value, 6);
    }

    [Fact]
    public void Store_LoadsModelFileAddedAfterFirstMiss()
    {
        using var temp = new TempModelDirectory();
        var store = temp.CreateStore();
        Assert.False(store.TryPredict(new MatchFeatures(1, 1, 0, true), out _));

        var mlContext = new MLContext(seed: 1);
        var rows = Enumerable.Range(0, 20)
            .Select(index => new MatchTrainingRow
            {
                Label = index % 2 == 0,
                MatchedWeightRatio = index % 2 == 0 ? 1f : 0f,
                MatchedCountRatio = index % 2 == 0 ? 1f : 0f,
                ExperienceGap = index % 2 == 0 ? 1f : -1f,
                HasAllRequired = index % 2 == 0 ? 1f : 0f
            })
            .ToList();
        var data = mlContext.Data.LoadFromEnumerable(rows);
        var pipeline = mlContext.Transforms.Concatenate(
                "Features",
                nameof(MatchTrainingRow.MatchedWeightRatio),
                nameof(MatchTrainingRow.MatchedCountRatio),
                nameof(MatchTrainingRow.ExperienceGap),
                nameof(MatchTrainingRow.HasAllRequired))
            .Append(mlContext.BinaryClassification.Trainers.FastTree(new FastTreeBinaryTrainer.Options
            {
                LabelColumnName = "Label",
                FeatureColumnName = "Features",
                Seed = 1
            }));
        var model = pipeline.Fit(data);
        temp.CreateStore().Save(model, data.Schema);

        Assert.True(store.TryPredict(new MatchFeatures(1, 1, 0, true), out var probability));
        Assert.InRange(probability, 0, 1);
        Assert.NotNull(store.ModelVersion);
    }

    [Fact]
    public async Task Store_SaveFailure_KeepsPreviousModelAndFile()
    {
        using var temp = new TempModelDirectory();
        var store = temp.CreateStore();

        var mlContext = new MLContext(seed: 1);
        var rows = Enumerable.Range(0, 20)
            .Select(index => new MatchTrainingRow
            {
                Label = index % 2 == 0,
                MatchedWeightRatio = index % 2 == 0 ? 1f : 0f,
                MatchedCountRatio = index % 2 == 0 ? 1f : 0f,
                ExperienceGap = index % 2 == 0 ? 1f : -1f,
                HasAllRequired = index % 2 == 0 ? 1f : 0f
            })
            .ToList();
        var data = mlContext.Data.LoadFromEnumerable(rows);
        var pipeline = mlContext.Transforms.Concatenate(
                "Features",
                nameof(MatchTrainingRow.MatchedWeightRatio),
                nameof(MatchTrainingRow.MatchedCountRatio),
                nameof(MatchTrainingRow.ExperienceGap),
                nameof(MatchTrainingRow.HasAllRequired))
            .Append(mlContext.BinaryClassification.Trainers.FastTree(new FastTreeBinaryTrainer.Options
            {
                LabelColumnName = "Label",
                FeatureColumnName = "Features",
                Seed = 1
            }));
        store.Save(pipeline.Fit(data), data.Schema);
        Assert.True(store.TryPredict(new MatchFeatures(1, 1, 0, true), out _));
        var bytesBefore = await File.ReadAllBytesAsync(temp.ModelPath);

        Assert.ThrowsAny<Exception>(() => store.Save(new ThrowingTransformer(), data.Schema));

        Assert.Equal(bytesBefore, await File.ReadAllBytesAsync(temp.ModelPath));
        Assert.True(store.TryPredict(new MatchFeatures(1, 1, 0, true), out _));
    }

    [Fact]
    public async Task ConcurrentGetAsync_SameJobAndResume_BothSucceedWithOneRow()
    {
        var dbFile = Path.Combine(Path.GetTempPath(), $"hotjob-ml-concurrent-{Guid.NewGuid():N}.db");
        var connectionString = $"Data Source={dbFile}";
        TestFixture? fx = null;
        try
        {
            fx = await TestFixture.CreateAsync(sqliteConnectionString: connectionString);
            using var temp = new TempModelDirectory();
            var clock = new FakeTimeProvider(Start);
            var (candidate, resume) = await MatchTestData.CreateCandidateAsync(fx, "race@example.com", ("C#", 5));
            var company = await MatchTestData.CreateCompanyAsync(fx);
            var csharp = await MatchTestData.GetOrCreateSkillAsync(fx, "C#");
            var job = await MatchTestData.CreateJobAsync(fx, company.Id, [(csharp.Id, 10)], experienceRequired: 1);

            var options = new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseSqlite(connectionString)
                .Options;
            var secondDb = new ApplicationDbContext(options);
            var service = CreateService(fx, temp, clock);
            var second = new MatchScoreService(
                secondDb,
                temp.CreateStore(),
                new CandidatePremiumService(secondDb, clock),
                Options.Create(temp.CreateOptions()),
                clock,
                NullLogger<MatchScoreService>.Instance);

            var results = await Task.WhenAll(
                service.GetAsync(candidate.UserId, job.Id, resume.Id),
                second.GetAsync(candidate.UserId, job.Id, resume.Id));

            Assert.All(results, result => Assert.True(result.Success, string.Join("; ", result.Errors)));
            Assert.Equal(results[0].Data!.MatchPercentage, results[1].Data!.MatchPercentage, 6);

            fx.Db.ChangeTracker.Clear();
            Assert.Equal(1, await fx.Db.MatchScores.CountAsync());
            await secondDb.DisposeAsync();
        }
        finally
        {
            if (fx is not null)
            {
                await fx.DisposeAsync();
            }

            SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
            {
                var file = dbFile + suffix;
                try
                {
                    if (File.Exists(file))
                    {
                        File.Delete(file);
                    }
                }
                catch (IOException)
                {
                    // Best-effort cleanup of a unique temp file; a pooled SQLite
                    // connection may still hold it briefly.
                }
            }
        }
    }

    [Fact]
    public async Task GetStoredForJobs_CachedCurrentRowDiverged_UsesFreshPercentageAndRefreshesRow()
    {
        await using var fx = await TestFixture.CreateAsync();
        using var temp = new TempModelDirectory();
        var clock = new FakeTimeProvider(Start);
        var (candidate, resume) = await MatchTestData.CreateCandidateAsync(fx, "stored-diverged@example.com", ("C#", 2));
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var csharp = await MatchTestData.GetOrCreateSkillAsync(fx, "C#");
        var sql = await MatchTestData.GetOrCreateSkillAsync(fx, "SQL");
        var job = await MatchTestData.CreateJobAsync(
            fx, company.Id, [(csharp.Id, 9), (sql.Id, 6)], experienceRequired: 3);
        fx.Db.MatchScores.Add(new MatchScore
        {
            JobPostingId = job.Id,
            ResumeId = resume.Id,
            MatchPercentage = 90,
            AlgorithmUsed = MatchScoreService.CoverageAlgorithm,
            CalculatedAt = Start.UtcDateTime.AddDays(-1)
        });
        await fx.Db.SaveChangesAsync();

        var result = await CreateService(fx, temp, clock)
            .GetStoredForJobsAsync(candidate.UserId, [job.Id]);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal(60, result.Data![job.Id], 6);
        Assert.Equal(60, (await fx.Db.MatchScores.SingleAsync()).MatchPercentage, 6);
    }

    private sealed class FakeModelStore : IMatchModelStore
    {
        public string? ModelVersion { get; set; }

        public double Probability { get; set; }

        public string ModelFilePath => "fake-model";

        public bool IsModelAvailable => ModelVersion is not null;

        public bool TryPredict(MatchFeatures features, out double probability)
        {
            probability = Probability;
            return ModelVersion is not null;
        }

        public void Save(ITransformer model, DataViewSchema schema) => ModelVersion ??= "saved";

        public void Invalidate() => ModelVersion = null;

        public void RetireServingModel() => ModelVersion = null;
    }


    [Theory]
    [InlineData("FastTreeBinary:v1", true)]
    [InlineData("FastTreeBinary", true)]
    [InlineData("weighted-rule", false)]
    [InlineData(null, false)]
    public void IsModelAlgorithm_RecognisesVersionedAndLegacyMarkers(string? algorithm, bool expected) =>
        Assert.Equal(expected, MatchScoreService.IsModelAlgorithm(algorithm));

    [Fact]
    public void FailedPrediction_ClearsStaleModelVersion()
    {
        using var temp = new TempModelDirectory();
        var store = temp.CreateStore();
        SetField(store, "model", new ThrowingTransformer());
        SetField(store, "modelVersion", "stale");
        SetField(store, "loadAttempted", true);

        Assert.False(store.TryPredict(new MatchFeatures(1, 1, 0, true), out _));
        Assert.Null(store.ModelVersion);
    }

    private static void SetField(object target, string name, object? value) =>
        typeof(MatchModelStore).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(target, value);

    private sealed class ThrowingTransformer : ITransformer
    {
        public bool IsRowToRowMapper => false;

        public DataViewSchema GetOutputSchema(DataViewSchema inputSchema) =>
            throw new InvalidOperationException("bad model");

        public IDataView Transform(IDataView input) =>
            throw new InvalidOperationException("bad model");

        public IRowToRowMapper GetRowToRowMapper(DataViewSchema inputSchema) =>
            throw new InvalidOperationException("bad model");

        public void Save(ModelSaveContext context) =>
            throw new InvalidOperationException("bad model");
    }

}
