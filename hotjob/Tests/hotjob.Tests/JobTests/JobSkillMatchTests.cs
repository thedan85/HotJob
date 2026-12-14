using hotjob.Data;
using hotjob.DTOs.ML;
using hotjob.Models;
using hotjob.Models.Job;
using hotjob.Models.ML;
using hotjob.Models.Resume;
using hotjob.Models.Users;
using hotjob.Repositories.Job;
using hotjob.Services.Billing;
using hotjob.Services.Common;
using hotjob.Services.Job;
using hotjob.Services.ML;
using hotjob.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging.Abstractions;

namespace hotjob.Tests.JobTests;

public sealed class JobSkillMatchTests
{
    private static JobService CreateService(TestFixture fx) =>
        new(
            fx.Db,
            new JobPostingRepository(fx.Db),
            new EntitlementService(fx.Db, TimeProvider.System),
            new StubJobAlertService(),
            NullLogger<JobService>.Instance, TimeProvider.System);

    private static async Task<(string UserId, int ResumeId)> SeedCandidateWithSkillsAsync(
        TestFixture fx,
        params string[] skillNames)
    {
        var (candidate, resume) = await MatchTestData.CreateCandidateAsync(
            fx,
            $"{Guid.NewGuid():N}@example.com",
            skillNames.Select(name => (name, 1)).ToArray());

        return (candidate.UserId, resume.Id);
    }

    private static async Task<int> SeedJobAsync(
        TestFixture fx,
        string title,
        string[] skillNames,
        int? resumeId = null,
        double? score = null,
        string city = "Hanoi",
        JobType jobType = JobType.FullTime,
        DateTime? expiryDate = null,
        CompanyStatus companyStatus = CompanyStatus.Approved)
    {
        var company = new CompanyProfile
        {
            CompanyName = $"Company {Guid.NewGuid():N}",
            Location = city,
            Status = companyStatus
        };
        fx.Db.CompanyProfiles.Add(company);
        await fx.Db.SaveChangesAsync();

        var job = new JobPosting
        {
            CompanyProfileId = company.Id,
            Title = title,
            Description = "Build things",
            JobType = jobType,
            ExpiryDate = expiryDate,
            Status = JobStatus.Published,
            CreatedAt = DateTime.UtcNow
        };
        fx.Db.JobPostings.Add(job);
        await fx.Db.SaveChangesAsync();

        foreach (var skillName in skillNames)
        {
            var skill = await MatchTestData.GetOrCreateSkillAsync(fx, skillName);
            fx.Db.JobSkills.Add(new JobSkill
            {
                JobPostingId = job.Id,
                SkillId = skill.Id
            });
        }

        if (resumeId.HasValue && score.HasValue)
        {
            fx.Db.MatchScores.Add(new MatchScore
            {
                JobPostingId = job.Id,
                ResumeId = resumeId.Value,
                MatchPercentage = score.Value,
                AlgorithmUsed = MatchScore.CoverageAlgorithm
            });
        }

        await fx.Db.SaveChangesAsync();
        return job.Id;
    }

    [Fact]
    public async Task GetJobsMatchingResumeAsync_ReturnsMatchingJobsWithSkills()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (userId, resumeId) = await SeedCandidateWithSkillsAsync(fx, "C#", "SQL");
        var jobId = await SeedJobAsync(
            fx, "Senior .NET", ["C#", "SQL"], resumeId: resumeId, score: 80);

        var result = await CreateService(fx).GetJobsMatchingResumeAsync(
            userId, resumeId, null, null, 1, 1, 20);

        Assert.True(result.Success);
        var item = Assert.Single(result.Data!.Items);
        Assert.Equal(jobId, item.Id);
        Assert.Equal(2, item.MatchedSkillCount);
        Assert.Equal(new[] { "C#", "SQL" }, item.MatchedSkills.Select(skill => skill.SkillName));
        Assert.Equal(80d, item.MatchPercentage!.Value);
    }

    [Fact]
    public async Task GetJobsMatchingResumeAsync_ResumeWithNoSkills_ReturnsEmpty()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (userId, resumeId) = await SeedCandidateWithSkillsAsync(fx);

        var result = await CreateService(fx).GetJobsMatchingResumeAsync(
            userId, resumeId, null, null, 1, 1, 20);

        Assert.True(result.Success);
        Assert.Equal(0, result.Data!.TotalCount);
        Assert.Empty(result.Data.Items);
    }

    [Fact]
    public async Task GetJobsMatchingResumeAsync_MinSkillMatchesFilters()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (userId, resumeId) = await SeedCandidateWithSkillsAsync(fx, "C#", "SQL");
        await SeedJobAsync(fx, "One match", ["C#"]);

        var result = await CreateService(fx).GetJobsMatchingResumeAsync(
            userId, resumeId, null, null, 2, 1, 20);

        Assert.True(result.Success);
        Assert.Empty(result.Data!.Items);
    }

    [Fact]
    public async Task GetJobsMatchingResumeAsync_SortsByCoverageThenMatchedCount()    {
        await using var fx = await TestFixture.CreateAsync();
        var (userId, resumeId) = await SeedCandidateWithSkillsAsync(fx, "C#", "SQL");
        await SeedJobAsync(fx, "A", ["C#", "SQL"], resumeId: resumeId, score: 50);
        await SeedJobAsync(fx, "B", ["C#", "SQL"], resumeId: resumeId, score: 90);
        await SeedJobAsync(fx, "C", ["C#"], resumeId: resumeId, score: 100);
        await SeedJobAsync(fx, "D", ["C#", "SQL"], resumeId: resumeId, score: 100);

        var result = await CreateService(fx).GetJobsMatchingResumeAsync(
            userId, resumeId, null, null, 1, 1, 20);

        Assert.True(result.Success);
        // Coverage ranks first: C is unscored but its recomputed coverage is 100% (1 of 1 skills),
        // ahead of B (90%) and A (50%) even though both match more skills.
        Assert.Equal(new[] { "C", "B", "A" }, result.Data!.Items.Select(item => item.Title));
    }

    [Fact]
    public async Task GetJobsMatchingResumeAsync_CoverageOutranksMatchedCount_AndCountBreaksTies()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (userId, resumeId) = await SeedCandidateWithSkillsAsync(fx, "C#", "SQL");
        await SeedJobAsync(fx, "Two matches 40", ["C#", "SQL"], resumeId: resumeId, score: 40);
        await SeedJobAsync(fx, "One match 90", ["C#"], resumeId: resumeId, score: 90);

        var result = await CreateService(fx).GetJobsMatchingResumeAsync(
            userId, resumeId, null, null, 1, 1, 20);

        Assert.True(result.Success);
        Assert.Equal(new[] { "One match 90", "Two matches 40" }, result.Data!.Items.Select(item => item.Title));

        await using var fx2 = await TestFixture.CreateAsync();
        var (userId2, resumeId2) = await SeedCandidateWithSkillsAsync(fx2, "C#", "SQL");
        await SeedJobAsync(fx2, "One match 50", ["C#"], resumeId: resumeId2, score: 50);
        await SeedJobAsync(fx2, "Two matches 50", ["C#", "SQL"], resumeId: resumeId2, score: 50);

        var tied = await CreateService(fx2).GetJobsMatchingResumeAsync(
            userId2, resumeId2, null, null, 1, 1, 20);

        Assert.True(tied.Success);
        Assert.Equal(new[] { "Two matches 50", "One match 50" }, tied.Data!.Items.Select(item => item.Title));    }

    [Fact]
    public async Task GetJobsMatchingResumeAsync_OtherUserResume_ReturnsNotFound()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (_, resumeId) = await SeedCandidateWithSkillsAsync(fx, "C#");

        var result = await CreateService(fx).GetJobsMatchingResumeAsync(
            "other-user", resumeId, null, null, 1, 1, 20);

        Assert.False(result.Success);
        Assert.Equal(ServiceErrorType.NotFound, result.ErrorType);
    }

    [Fact]
    public async Task GetJobsMatchingResumeAsync_MissingResume_ReturnsNotFound()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (userId, _) = await SeedCandidateWithSkillsAsync(fx, "C#");

        var result = await CreateService(fx).GetJobsMatchingResumeAsync(
            userId, 9999, null, null, 1, 1, 20);

        Assert.False(result.Success);
        Assert.Equal(ServiceErrorType.NotFound, result.ErrorType);
    }

    [Fact]
    public async Task GetJobsMatchingResumeAsync_ExpiredJobExcluded()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (userId, resumeId) = await SeedCandidateWithSkillsAsync(fx, "C#");
        await SeedJobAsync(
            fx, "Expired", ["C#"], expiryDate: DateTime.UtcNow.AddDays(-1));

        var result = await CreateService(fx).GetJobsMatchingResumeAsync(
            userId, resumeId, null, null, 1, 1, 20);

        Assert.True(result.Success);
        Assert.Empty(result.Data!.Items);
    }

    [Theory]
    [InlineData(CompanyStatus.Pending)]
    [InlineData(CompanyStatus.Rejected)]
    public async Task GetJobsMatchingResumeAsync_PendingCompanyExcluded(CompanyStatus companyStatus)
    {
        await using var fx = await TestFixture.CreateAsync();
        var (userId, resumeId) = await SeedCandidateWithSkillsAsync(fx, "C#");
        await SeedJobAsync(
            fx, "Pending", ["C#"], companyStatus: companyStatus);

        var result = await CreateService(fx).GetJobsMatchingResumeAsync(
            userId, resumeId, null, null, 1, 1, 20);

        Assert.True(result.Success);
        Assert.Empty(result.Data!.Items);
    }

    [Fact]
    public async Task GetJobsMatchingResumeAsync_NoMatchScore_ReturnsNullPercentage()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (userId, resumeId) = await SeedCandidateWithSkillsAsync(fx, "C#");
        await SeedJobAsync(fx, "No score", ["C#"]);

        var result = await CreateService(fx).GetJobsMatchingResumeAsync(
            userId, resumeId, null, null, 1, 1, 20);

        Assert.True(result.Success);
        var item = Assert.Single(result.Data!.Items);
        Assert.Null(item.MatchPercentage);
    }

    [Fact]
    public async Task GetJobsMatchingResumeAsync_CityAndJobTypeFilters()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (userId, resumeId) = await SeedCandidateWithSkillsAsync(fx, "C#");
        await SeedJobAsync(fx, "Hanoi full time", ["C#"], city: "Hanoi", jobType: JobType.FullTime);
        await SeedJobAsync(fx, "Da Nang part time", ["C#"], city: "Da Nang", jobType: JobType.PartTime);

        var result = await CreateService(fx).GetJobsMatchingResumeAsync(
            userId, resumeId, "Ha", JobType.FullTime, 1, 1, 20);

        Assert.True(result.Success);
        var item = Assert.Single(result.Data!.Items);
        Assert.Equal("Hanoi full time", item.Title);
    }

    [Fact]
    public async Task GetJobsMatchingResumeAsync_ClampsPageAndMinMatches()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (userId, resumeId) = await SeedCandidateWithSkillsAsync(fx, "C#");
        await SeedJobAsync(fx, "One match", ["C#"]);

        var result = await CreateService(fx).GetJobsMatchingResumeAsync(
            userId, resumeId, null, null, 0, 0, 500);

        Assert.True(result.Success);
        Assert.Equal(1, result.Data!.Page);
        Assert.Equal(100, result.Data.PageSize);
        Assert.Single(result.Data.Items);
    }

    [Theory]
    [InlineData(1073741825, 20)]
    [InlineData(int.MaxValue, 100)]
    public async Task GetJobsMatchingResumeAsync_LargePage_ReturnsEmptyWithoutOverflow(int page, int pageSize)
    {
        await using var fx = await TestFixture.CreateAsync();
        var (userId, resumeId) = await SeedCandidateWithSkillsAsync(fx, "C#");
        await SeedJobAsync(fx, "One match", ["C#"]);

        var result = await CreateService(fx).GetJobsMatchingResumeAsync(
            userId, resumeId, null, null, 1, page, pageSize);

        Assert.True(result.Success);
        Assert.Equal(1, result.Data!.TotalCount);
        Assert.Equal(page, result.Data.Page);
        Assert.Empty(result.Data.Items);
    }

    [Fact]
    public async Task GetJobsMatchingResumeAsync_RanksByCoverageBeforeMatchedSkillCount()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (userId, resumeId) = await SeedCandidateWithSkillsAsync(fx, "C#", "SQL");
        // Two matched skills but low coverage.
        var lowCoverageId = await SeedJobAsync(
            fx, "Two matches low coverage", ["C#", "SQL"], resumeId: resumeId, score: 20);
        // One matched skill but high coverage: must rank first.
        var highCoverageId = await SeedJobAsync(
            fx, "One match high coverage", ["C#"], resumeId: resumeId, score: 90);

        var result = await CreateService(fx).GetJobsMatchingResumeAsync(
            userId, resumeId, null, null, 1, 1, 20);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal(
            new[] { highCoverageId, lowCoverageId },
            result.Data!.Items.Select(item => item.Id).ToArray());
        Assert.Equal(2, result.Data.Items[1].MatchedSkillCount);
    }

    [Fact]
    public async Task GetJobsMatchingResumeAsync_UnscoredJob_RanksByRecomputedCoverage()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (userId, resumeId) = await SeedCandidateWithSkillsAsync(fx, "C#");
        var viewedId = await SeedJobAsync(fx, "Viewed 30", ["C#"], resumeId: resumeId, score: 30);
        var unseenId = await SeedJobAsync(fx, "Unseen 90", ["C#"]);
        var svc = new JobService(
            fx.Db,
            new JobPostingRepository(fx.Db),
            new EntitlementService(fx.Db, TimeProvider.System),
            new StubJobAlertService(),
            NullLogger<JobService>.Instance,
            TimeProvider.System,
            broadcaster: null,
            matchScoreService: new EnsuringMatchScoreService(fx.Db, new Dictionary<int, double> { [unseenId] = 90 }));

        var result = await svc.GetJobsMatchingResumeAsync(userId, resumeId, null, null, 1, 1, 20);

        Assert.True(result.Success);
        Assert.Equal(new[] { unseenId, viewedId }, result.Data!.Items.Select(item => item.Id).ToArray());
        Assert.Equal(90d, result.Data.Items[0].MatchPercentage!.Value);
    }

    [Fact]
    public async Task GetJobsMatchingResumeAsync_RealScoring_UnscoredJobRanksFirstAndPersists()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (userId, resumeId) = await SeedCandidateWithSkillsAsync(fx, "C#");
        var viewedId = await SeedJobAsync(fx, "Viewed 30", ["C#"], resumeId: resumeId, score: 30);

        // Unseen job: C# weight 9 (matched) + Python weight 1 (unmatched) => real coverage 90.
        var company = new CompanyProfile
        {
            CompanyName = $"Company {Guid.NewGuid():N}",
            Location = "Hanoi",
            Status = CompanyStatus.Approved
        };
        fx.Db.CompanyProfiles.Add(company);
        await fx.Db.SaveChangesAsync();
        var unseen = new JobPosting
        {
            CompanyProfileId = company.Id,
            Title = "Unseen 90",
            Description = "Build things",
            JobType = JobType.FullTime,
            Status = JobStatus.Published,
            CreatedAt = DateTime.UtcNow
        };
        fx.Db.JobPostings.Add(unseen);
        await fx.Db.SaveChangesAsync();
        var csharp = await MatchTestData.GetOrCreateSkillAsync(fx, "C#");
        var python = await MatchTestData.GetOrCreateSkillAsync(fx, "Python");
        fx.Db.JobSkills.AddRange(
            new JobSkill { JobPostingId = unseen.Id, SkillId = csharp.Id, ImportanceWeight = 9 },
            new JobSkill { JobPostingId = unseen.Id, SkillId = python.Id, ImportanceWeight = 1 });
        await fx.Db.SaveChangesAsync();
        fx.Db.ChangeTracker.Clear();

        var realScores = new MatchScoreService(
            fx.Db,
            new FakeMatchModelStore(),
            new CandidatePremiumService(fx.Db, TimeProvider.System),
            Options.Create(new MatchScoreOptions()),
            TimeProvider.System,
            NullLogger<MatchScoreService>.Instance);
        var svc = new JobService(
            fx.Db,
            new JobPostingRepository(fx.Db),
            new EntitlementService(fx.Db, TimeProvider.System),
            new StubJobAlertService(),
            NullLogger<JobService>.Instance,
            TimeProvider.System,
            broadcaster: null,
            matchScoreService: realScores);

        var result = await svc.GetJobsMatchingResumeAsync(userId, resumeId, null, null, 1, 1, 20);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal(new[] { unseen.Id, viewedId }, result.Data!.Items.Select(item => item.Id).ToArray());
        Assert.Equal(90d, result.Data.Items[0].MatchPercentage!.Value, 6);
        var stored = await fx.Db.MatchScores.AsNoTracking().SingleAsync(score => score.JobPostingId == unseen.Id);
        Assert.Equal(MatchScore.CoverageAlgorithm, stored.AlgorithmUsed);
        Assert.Equal(90d, stored.MatchPercentage, 6);
    }

    [Fact]
    public async Task GetJobsMatchingResumeAsync_MinYearsPartialCredit_RanksByExactCredit()
    {
        await using var fx = await TestFixture.CreateAsync();
        // Resume: C# = 1 year. Both jobs match exactly one skill (C#).
        var (userId, resumeId) = await SeedCandidateWithSkillsAsync(fx, "C#");
        var csharp = await MatchTestData.GetOrCreateSkillAsync(fx, "C#");
        var python = await MatchTestData.GetOrCreateSkillAsync(fx, "Python");

        async Task<int> SeedWeightedJobAsync(string title, (int SkillId, double Weight, int MinYears)[] skills)
        {
            var company = new CompanyProfile
            {
                CompanyName = $"Company {Guid.NewGuid():N}",
                Location = "Hanoi",
                Status = CompanyStatus.Approved
            };
            fx.Db.CompanyProfiles.Add(company);
            await fx.Db.SaveChangesAsync();
            var job = new JobPosting
            {
                CompanyProfileId = company.Id,
                Title = title,
                Description = "Build things",
                JobType = JobType.FullTime,
                Status = JobStatus.Published,
                CreatedAt = DateTime.UtcNow
            };
            fx.Db.JobPostings.Add(job);
            await fx.Db.SaveChangesAsync();
            foreach (var (skillId, weight, minYears) in skills)
            {
                fx.Db.JobSkills.Add(new JobSkill
                {
                    JobPostingId = job.Id,
                    SkillId = skillId,
                    ImportanceWeight = weight,
                    MinYears = minYears
                });
            }

            await fx.Db.SaveChangesAsync();
            return job.Id;
        }

        // Job A: C# w5 Min0 (full credit) + Python w5 => true 50%, stored 50.
        var viewedId = await SeedWeightedJobAsync("Viewed 50", [(csharp.Id, 5, 0), (python.Id, 5, 0)]);
        fx.Db.MatchScores.Add(new MatchScore
        {
            JobPostingId = viewedId,
            ResumeId = resumeId,
            MatchPercentage = 50,
            AlgorithmUsed = MatchScore.CoverageAlgorithm
        });
        // Job B: C# w9 Min10 (credit 1/10 => 0.9) + Python w1 => true 9%, unscored.
        // Full-credit projection would rank B at 90 above A; exact credit must rank A first.
        var unseenId = await SeedWeightedJobAsync("Unseen 9", [(csharp.Id, 9, 10), (python.Id, 1, 0)]);
        await fx.Db.SaveChangesAsync();
        fx.Db.ChangeTracker.Clear();

        var realScores = new MatchScoreService(
            fx.Db,
            new FakeMatchModelStore(),
            new CandidatePremiumService(fx.Db, TimeProvider.System),
            Options.Create(new MatchScoreOptions()),
            TimeProvider.System,
            NullLogger<MatchScoreService>.Instance);
        var svc = new JobService(
            fx.Db,
            new JobPostingRepository(fx.Db),
            new EntitlementService(fx.Db, TimeProvider.System),
            new StubJobAlertService(),
            NullLogger<JobService>.Instance,
            TimeProvider.System,
            broadcaster: null,
            matchScoreService: realScores);

        var result = await svc.GetJobsMatchingResumeAsync(userId, resumeId, null, null, 1, 1, 20);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal(new[] { viewedId, unseenId }, result.Data!.Items.Select(item => item.Id).ToArray());
        Assert.Equal(50d, result.Data.Items[0].MatchPercentage!.Value, 6);
        Assert.Equal(9d, result.Data.Items[1].MatchPercentage!.Value, 6);

        // Second view (B now stored at its real 9%) keeps the same order.
        var second = await svc.GetJobsMatchingResumeAsync(userId, resumeId, null, null, 1, 1, 20);
        Assert.Equal(new[] { viewedId, unseenId }, second.Data!.Items.Select(item => item.Id).ToArray());
    }

    private sealed class EnsuringMatchScoreService(ApplicationDbContext db, IReadOnlyDictionary<int, double> scores) : IMatchScoreService
    {
        public async Task<ServiceResult<MatchScoreDto>> EnsureCoverageAsync(
            int candidateId,
            int jobId,
            int resumeId,
            CancellationToken cancellationToken = default)
        {
            var percentage = scores.GetValueOrDefault(jobId, 0);
            var row = await db.MatchScores.FirstOrDefaultAsync(score => score.JobPostingId == jobId && score.ResumeId == resumeId, cancellationToken);
            if (row is null)
            {
                db.MatchScores.Add(new MatchScore
                {
                    JobPostingId = jobId,
                    ResumeId = resumeId,
                    MatchPercentage = percentage,
                    AlgorithmUsed = MatchScore.CoverageAlgorithm
                });
            }
            else
            {
                row.MatchPercentage = percentage;
                row.AlgorithmUsed = MatchScore.CoverageAlgorithm;
            }

            await db.SaveChangesAsync(cancellationToken);
            return ServiceResult<MatchScoreDto>.Ok(new MatchScoreDto(true, jobId, resumeId, percentage, MatchScore.CoverageAlgorithm, DateTime.UtcNow, null));
        }

        public Task<ServiceResult<MatchScoreDto>> GetAsync(string? userId, int jobId, int? resumeId = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<ServiceResult<IReadOnlyDictionary<int, double>>> GetStoredForJobsAsync(string? userId, IReadOnlyList<int> jobIds, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<ServiceResult<AdvancedMatchScoreDto>> GetAdvancedAsync(string? userId, int jobId, int resumeId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<ServiceResult<MatchTrainingResultDto>> TrainAsync(string? trainedByUserId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    }
}
