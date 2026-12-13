using System.Text.Json;
using hotjob.Data;
using hotjob.Models;
using hotjob.Models.Admin;
using hotjob.Models.Application;
using hotjob.Services.Admin;
using hotjob.Models.Job;
using hotjob.Services.Billing;
using hotjob.Services.Common;
using hotjob.Services.ML;
using hotjob.Tests.Support;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace hotjob.Tests.MLTests;

/// <summary>Training guards, promotion rules and the trained model's scoring path (contract D9).</summary>
public sealed class MatchTrainingTests
{
    private static readonly DateTimeOffset Start = new(2026, 10, 27, 9, 0, 0, TimeSpan.Zero);

    private static MatchScoreService CreateService(
        TestFixture fx,
        TempModelDirectory temp,
        FakeTimeProvider clock,
        MatchModelStore? store = null,
        int minTrainingRecords = 50,
        IAdminAuditService? auditService = null) =>
        new(
            fx.Db,
            store ?? temp.CreateStore(),
            new CandidatePremiumService(fx.Db, clock),
            Options.Create(temp.CreateOptions(minTrainingRecords)),
            clock,
            NullLogger<MatchScoreService>.Instance,
            auditService);

    private static async Task SeedApplicationsAsync(
        TestFixture fx,
        int companyId,
        hotjob.Models.Users.Candidate candidate,
        hotjob.Models.Resume.Resume resume,
        int skillId,
        ApplicationStatus status,
        int count,
        string? latestNote = null)
    {
        // One candidate per application so the candidate-grouped split can hold
        // whole candidates out, with the skills the outcome was decided on frozen
        // into each application's snapshots (the probe candidate/resume only
        // defines the skill set every seeded candidate shares).
        var probeSkills = await fx.Db.ResumeSkills
            .AsNoTracking()
            .Where(skill => skill.ResumeId == resume.Id)
            .OrderBy(skill => skill.SkillId)
            .Select(skill => new { skill.SkillId, skill.Skill.Name, skill.YearsOfExperience })
            .ToListAsync();
        var resumeSnapshot = new ResumeSnapshot(
            resume.Title,
            resume.Summary,
            resume.FileUrl,
            [],
            [],
            probeSkills
                .Select(skill => new SnapshotSkill(skill.SkillId, skill.Name, skill.YearsOfExperience))
                .ToArray());

        for (var index = 0; index < count; index++)
        {
            var (freshCandidate, freshResume) = await MatchTestData.CreateCandidateAsync(
                fx,
                $"train-{Guid.NewGuid():N}@example.com",
                probeSkills.Select(skill => (skill.Name, skill.YearsOfExperience)).ToArray());
            var job = await MatchTestData.CreateJobAsync(
                fx,
                companyId,
                [(skillId, 10)],
                experienceRequired: 1,
                title: $"Training role {status} {index}");
            var application = await MatchTestData.CreateApplicationAsync(
                fx, job, freshResume, freshCandidate, status, latestNote);
            application.SnapshotJson = JsonSerializer.Serialize(resumeSnapshot);
            application.JobSnapshotJson = JsonSerializer.Serialize(
                new JobSnapshot(1, [new JobSnapshotSkill(skillId, 10, 0)]));
            await fx.Db.SaveChangesAsync();
        }
    }

[Fact]
    public async Task Train_BelowMinimumRecords_ReportsInsufficientData_AndKeepsWeightedRule()
    {
        await using var fx = await TestFixture.CreateAsync();
        using var temp = new TempModelDirectory();
        var clock = new FakeTimeProvider(Start);
        var (candidate, resume) = await MatchTestData.CreateCandidateAsync(fx, "guard-count@example.com", ("C#", 5));
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var csharp = await MatchTestData.GetOrCreateSkillAsync(fx, "C#");
        var java = await MatchTestData.GetOrCreateSkillAsync(fx, "Java");
        await SeedApplicationsAsync(fx, company.Id, candidate, resume, csharp.Id, ApplicationStatus.Offered, 5);
        await SeedApplicationsAsync(fx, company.Id, candidate, resume, java.Id, ApplicationStatus.Rejected, 5);
        var trainer = await fx.SeedUserAsync("trainer-guard@example.com", "Str0ng!Pass", AppRoles.Admin);

        var service = CreateService(fx, temp, clock);
        var result = await service.TrainAsync(trainer.Id);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.False(result.Data!.Trained);
        Assert.False(result.Data.Promoted);
        Assert.Equal(10, result.Data.RecordCount);
        Assert.Null(result.Data.Accuracy);
        Assert.Null(result.Data.ModelPath);
        Assert.Contains("Insufficient data", result.Data.Message);
        Assert.False(File.Exists(temp.ModelPath));
        Assert.Equal(0, await fx.Db.ModelTrainingLogs.CountAsync());

        var probe = await MatchTestData.CreateJobAsync(fx, company.Id, [(csharp.Id, 10)], experienceRequired: 1);
        var score = await service.GetAsync(candidate.UserId, probe.Id, resume.Id);
        Assert.Equal(MatchScoreService.CoverageAlgorithm, score.Data!.AlgorithmUsed);
    }

    [Fact]
    public async Task Train_WhenAClassHasFewerThanFiveRows_ReportsInsufficientData()
    {
        await using var fx = await TestFixture.CreateAsync();
        using var temp = new TempModelDirectory();
        var clock = new FakeTimeProvider(Start);
        var (candidate, resume) = await MatchTestData.CreateCandidateAsync(fx, "guard-class@example.com", ("C#", 5));
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var csharp = await MatchTestData.GetOrCreateSkillAsync(fx, "C#");
        var java = await MatchTestData.GetOrCreateSkillAsync(fx, "Java");
        await SeedApplicationsAsync(fx, company.Id, candidate, resume, csharp.Id, ApplicationStatus.Offered, 4);
        await SeedApplicationsAsync(fx, company.Id, candidate, resume, java.Id, ApplicationStatus.Rejected, 46);
        var trainer = await fx.SeedUserAsync("trainer-class@example.com", "Str0ng!Pass", AppRoles.Admin);

        var service = CreateService(fx, temp, clock);
        var result = await service.TrainAsync(trainer.Id);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.False(result.Data!.Trained);
        Assert.Equal(50, result.Data.RecordCount);
        Assert.Contains("Insufficient data", result.Data.Message);
        Assert.False(File.Exists(temp.ModelPath));
        Assert.Equal(0, await fx.Db.ModelTrainingLogs.CountAsync());
    }

    [Fact]
    public async Task Train_WithEnoughBalancedData_PromotesModel_AndScoresWithModel()
    {
        await using var fx = await TestFixture.CreateAsync();
        using var temp = new TempModelDirectory();
        var clock = new FakeTimeProvider(Start);
        var (candidate, resume) = await MatchTestData.CreateCandidateAsync(fx, "train-success@example.com", ("C#", 5));
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var trainer = await fx.SeedUserAsync("trainer@example.com", "Str0ng!Pass", AppRoles.Admin);
        var csharp = await MatchTestData.GetOrCreateSkillAsync(fx, "C#");
        var java = await MatchTestData.GetOrCreateSkillAsync(fx, "Java");
        await SeedApplicationsAsync(fx, company.Id, candidate, resume, csharp.Id, ApplicationStatus.Offered, 25);
        await SeedApplicationsAsync(fx, company.Id, candidate, resume, java.Id, ApplicationStatus.Rejected, 20);
        await SeedApplicationsAsync(fx, company.Id, candidate, resume, java.Id, ApplicationStatus.Withdrawn, 5);

        // Auto-rejections from closing a job are not hiring decisions and must not train.
        await SeedApplicationsAsync(
            fx, company.Id, candidate, resume, java.Id, ApplicationStatus.Rejected, 10, latestNote: "Job closed");

        var probe = await MatchTestData.CreateJobAsync(fx, company.Id, [(csharp.Id, 10)], experienceRequired: 1);
        var store = temp.CreateStore();
        var service = CreateService(fx, temp, clock, store);

        var before = await service.GetAsync(candidate.UserId, probe.Id, resume.Id);
        Assert.Equal(MatchScoreService.CoverageAlgorithm, before.Data!.AlgorithmUsed);

        var result = await service.TrainAsync(trainer.Id);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.True(result.Data!.Trained);
        Assert.True(result.Data.Promoted);
        Assert.Equal(50, result.Data.RecordCount);
        Assert.InRange(result.Data.Accuracy!.Value, 0, 1);
        Assert.NotNull(result.Data.ModelPath);
        Assert.True(File.Exists(result.Data.ModelPath));

        var log = await fx.Db.ModelTrainingLogs.SingleAsync();
        Assert.Equal(50, log.RecordCount);
        Assert.Equal(result.Data.Accuracy.Value, log.AccuracyScore, 10);
        Assert.Equal(result.Data.ModelPath, log.ModelFilePath);
        Assert.Equal(trainer.Id, log.TrainedByUserId);
        Assert.True(log.IsActive);
        Assert.Equal(clock.GetUtcNow().UtcDateTime, log.TrainedAt);

        var after = await service.GetAsync(candidate.UserId, probe.Id, resume.Id);
        Assert.Equal(MatchScoreService.CoverageAlgorithm, after.Data!.AlgorithmUsed);
        Assert.InRange(after.Data.MatchPercentage, 0, 100);

        // A partial skill match must show its real coverage even with a promoted model active.
        var partial = await MatchTestData.CreateJobAsync(
            fx, company.Id, [(csharp.Id, 10), (java.Id, 10)], experienceRequired: 1);
        var partialScore = await service.GetAsync(candidate.UserId, partial.Id, resume.Id);
        Assert.Equal(MatchScoreService.CoverageAlgorithm, partialScore.Data!.AlgorithmUsed);
        Assert.InRange(partialScore.Data.MatchPercentage, 0, 100);

        // A promoted model no longer changes scoring, so the cached row stays valid.
        clock.Advance(TimeSpan.FromHours(1));

        var refreshed = await service.GetAsync(candidate.UserId, probe.Id, resume.Id);

        Assert.Equal(after.Data.CalculatedAt, refreshed.Data!.CalculatedAt);
        Assert.Equal(MatchScoreService.CoverageAlgorithm, refreshed.Data.AlgorithmUsed);
        Assert.Equal(1, await fx.Db.MatchScores.CountAsync(score => score.JobPostingId == probe.Id));
    }

    [Fact]
    public async Task Train_WithLowerAccuracy_KeepsTheActiveModel_ButStillLogsTheRun()
    {
        await using var fx = await TestFixture.CreateAsync();
        using var temp = new TempModelDirectory();
        var clock = new FakeTimeProvider(Start);
        var (candidate, resume) = await MatchTestData.CreateCandidateAsync(fx, "promotion@example.com", ("C#", 5));
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var csharp = await MatchTestData.GetOrCreateSkillAsync(fx, "C#");
        var java = await MatchTestData.GetOrCreateSkillAsync(fx, "Java");
        await SeedApplicationsAsync(fx, company.Id, candidate, resume, csharp.Id, ApplicationStatus.Offered, 25);
        await SeedApplicationsAsync(fx, company.Id, candidate, resume, java.Id, ApplicationStatus.Rejected, 25);
        var trainer = await fx.SeedUserAsync("trainer-promote@example.com", "Str0ng!Pass", AppRoles.Admin);
        var service = CreateService(fx, temp, clock);

        var first = await service.TrainAsync(trainer.Id);
        Assert.True(first.Data!.Promoted);
        Assert.True(File.Exists(temp.ModelPath));
        var bytesBefore = await File.ReadAllBytesAsync(temp.ModelPath);

        // Pretend the active model scored perfectly; any realistic retrain cannot beat it.
        var active = await fx.Db.ModelTrainingLogs.SingleAsync(log => log.IsActive);
        active.AccuracyScore = 1.0;
        await fx.Db.SaveChangesAsync();

        // Identical features with opposite labels force the retrain below 100% hold-out accuracy.
        await fx.Db.ApplicationStatusHistories.ExecuteDeleteAsync();
        await fx.Db.Applications.ExecuteDeleteAsync();
        await SeedApplicationsAsync(fx, company.Id, candidate, resume, csharp.Id, ApplicationStatus.Offered, 25);
        await SeedApplicationsAsync(fx, company.Id, candidate, resume, csharp.Id, ApplicationStatus.Rejected, 25);

        var second = await service.TrainAsync(trainer.Id);

        Assert.True(second.Success, string.Join("; ", second.Errors));
        Assert.True(second.Data!.Trained);
        Assert.False(second.Data.Promoted);
        Assert.Equal(50, second.Data.RecordCount);
        Assert.Null(second.Data.ModelPath);
        Assert.Contains("previous model was kept", second.Data.Message);

        var logs = await fx.Db.ModelTrainingLogs.OrderBy(log => log.Id).ToListAsync();
        Assert.Equal(2, logs.Count);
        Assert.True(logs[0].IsActive);
        Assert.Equal(1.0, logs[0].AccuracyScore);
        Assert.False(logs[1].IsActive);
        Assert.Null(logs[1].ModelFilePath);
        Assert.Equal(1, logs.Count(log => log.IsActive));
        Assert.Equal(bytesBefore, await File.ReadAllBytesAsync(temp.ModelPath));
    }

    [Fact]
    public async Task TrainAsync_WithNonAdminOrMissingUserId_IsRejected()
    {
        await using var fx = await TestFixture.CreateAsync();
        using var temp = new TempModelDirectory();
        var clock = new FakeTimeProvider(Start);
        var (candidate, resume) = await MatchTestData.CreateCandidateAsync(fx, "not-admin@example.com", ("C#", 5));
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var csharp = await MatchTestData.GetOrCreateSkillAsync(fx, "C#");
        var java = await MatchTestData.GetOrCreateSkillAsync(fx, "Java");
        await SeedApplicationsAsync(fx, company.Id, candidate, resume, csharp.Id, ApplicationStatus.Offered, 25);
        await SeedApplicationsAsync(fx, company.Id, candidate, resume, java.Id, ApplicationStatus.Rejected, 25);
        var service = CreateService(fx, temp, clock);

        var byCandidate = await service.TrainAsync(candidate.UserId);
        Assert.False(byCandidate.Success);
        Assert.Equal(ServiceErrorType.Unauthorized, byCandidate.ErrorType);

        var anonymous = await service.TrainAsync(null);
        Assert.False(anonymous.Success);
        Assert.Equal(ServiceErrorType.Unauthorized, anonymous.ErrorType);

        Assert.Equal(0, await fx.Db.ModelTrainingLogs.CountAsync());
    }

    [Fact]
    public async Task TrainAsync_AdminRun_WritesAdminAuditEntry()
    {
        await using var fx = await TestFixture.CreateAsync();
        using var temp = new TempModelDirectory();
        var clock = new FakeTimeProvider(Start);
        var (candidate, resume) = await MatchTestData.CreateCandidateAsync(fx, "audit-train@example.com", ("C#", 5));
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var trainer = await fx.SeedUserAsync("trainer-audit@example.com", "Str0ng!Pass", AppRoles.Admin);
        fx.SignInAdmin(trainer.Id, "trainer-audit@example.com");
        var csharp = await MatchTestData.GetOrCreateSkillAsync(fx, "C#");
        var java = await MatchTestData.GetOrCreateSkillAsync(fx, "Java");
        await SeedApplicationsAsync(fx, company.Id, candidate, resume, csharp.Id, ApplicationStatus.Offered, 25);
        await SeedApplicationsAsync(fx, company.Id, candidate, resume, java.Id, ApplicationStatus.Rejected, 25);
        var service = CreateService(fx, temp, clock, auditService: fx.CreateAuditService());

        var result = await service.TrainAsync(trainer.Id);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.True(result.Data!.Trained);
        var audit = await fx.Db.AdminAuditLogs.SingleAsync(log => log.Action == AuditActions.ModelTrain);
        Assert.Equal(trainer.Id, audit.AdminUserId);
    }

    [Fact]
    public async Task TrainAsync_ExcludesSyntheticDemoApplications()
    {
        await using var fx = await TestFixture.CreateAsync();
        using var temp = new TempModelDirectory();
        var clock = new FakeTimeProvider(Start);
        var (candidate, resume) = await MatchTestData.CreateCandidateAsync(fx, "real-train@example.com", ("C#", 5));
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var trainer = await fx.SeedUserAsync("trainer-synthetic@example.com", "Str0ng!Pass", AppRoles.Admin);
        var csharp = await MatchTestData.GetOrCreateSkillAsync(fx, "C#");
        var java = await MatchTestData.GetOrCreateSkillAsync(fx, "Java");
        await SeedApplicationsAsync(fx, company.Id, candidate, resume, csharp.Id, ApplicationStatus.Offered, 25);
        await SeedApplicationsAsync(fx, company.Id, candidate, resume, java.Id, ApplicationStatus.Rejected, 25);

        var (syntheticCandidate, syntheticResume) = await MatchTestData.CreateCandidateAsync(
            fx, "ml-demo-candidate-99@example.invalid", ("C#", 5));
        for (var index = 0; index < 4; index++)
        {
            var job = await MatchTestData.CreateJobAsync(fx, company.Id, [(csharp.Id, 10)], experienceRequired: 1);
            var application = await MatchTestData.CreateApplicationAsync(
                fx, job, syntheticResume, syntheticCandidate, ApplicationStatus.Offered);
            application.SnapshotJson = JsonSerializer.Serialize(new ResumeSnapshot(
                syntheticResume.Title, syntheticResume.Summary, syntheticResume.FileUrl, [], [],
                [new SnapshotSkill(csharp.Id, "C#", 5)]));
            application.JobSnapshotJson = JsonSerializer.Serialize(
                new JobSnapshot(1, [new JobSnapshotSkill(csharp.Id, 10, 0)]));
            application.IsSynthetic = true;
            await fx.Db.SaveChangesAsync();
        }

        var result = await CreateService(fx, temp, clock).TrainAsync(trainer.Id);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal(50, result.Data!.RecordCount);
    }

    [Fact]
    public async Task TrainAsync_ExcludesDeactivatedUsers()
    {
        await using var fx = await TestFixture.CreateAsync();
        using var temp = new TempModelDirectory();
        var clock = new FakeTimeProvider(Start);
        var (candidate, resume) = await MatchTestData.CreateCandidateAsync(fx, "deactivated-train@example.com", ("C#", 5));
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var trainer = await fx.SeedUserAsync("trainer-deactivated@example.com", "Str0ng!Pass", AppRoles.Admin);
        var csharp = await MatchTestData.GetOrCreateSkillAsync(fx, "C#");
        var java = await MatchTestData.GetOrCreateSkillAsync(fx, "Java");
        await SeedApplicationsAsync(fx, company.Id, candidate, resume, csharp.Id, ApplicationStatus.Offered, 25);
        await SeedApplicationsAsync(fx, company.Id, candidate, resume, java.Id, ApplicationStatus.Rejected, 25);

        var candidateIds = await fx.Db.Applications
            .Select(application => application.CandidateId)
            .Distinct()
            .Take(10)
            .ToListAsync();
        var userIds = await fx.Db.Candidates
            .Where(row => candidateIds.Contains(row.Id))
            .Select(row => row.UserId)
            .ToListAsync();
        foreach (var user in await fx.Db.Users.Where(row => userIds.Contains(row.Id)).ToListAsync())
        {
            user.IsActive = false;
        }

        await fx.Db.SaveChangesAsync();

        var result = await CreateService(fx, temp, clock).TrainAsync(trainer.Id);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal(40, result.Data!.RecordCount);
    }

    [Fact]
    public async Task TrainAsync_PostDecisionLiveEdits_DoNotChangeTrainingFeatures()
    {
        await using var fx = await TestFixture.CreateAsync();
        using var temp = new TempModelDirectory();
        var clock = new FakeTimeProvider(Start);
        var (candidate, resume) = await MatchTestData.CreateCandidateAsync(fx, "snapshot-train@example.com", ("C#", 5));
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var trainer = await fx.SeedUserAsync("trainer-snapshot@example.com", "Str0ng!Pass", AppRoles.Admin);
        var csharp = await MatchTestData.GetOrCreateSkillAsync(fx, "C#");
        var java = await MatchTestData.GetOrCreateSkillAsync(fx, "Java");
        await SeedApplicationsAsync(fx, company.Id, candidate, resume, csharp.Id, ApplicationStatus.Offered, 25);
        await SeedApplicationsAsync(fx, company.Id, candidate, resume, java.Id, ApplicationStatus.Rejected, 25);

        var first = await CreateService(fx, temp, clock).TrainAsync(trainer.Id);
        Assert.True(first.Success, string.Join("; ", first.Errors));
        Assert.True(first.Data!.Trained);

        // Post-decision edits to the live CV and job must not reach historical rows.
        await fx.Db.ResumeSkills.ExecuteUpdateAsync(
            setters => setters.SetProperty(skill => skill.YearsOfExperience, 0));
        await fx.Db.JobSkills.ExecuteUpdateAsync(
            setters => setters.SetProperty(skill => skill.ImportanceWeight, 1d));

        var second = await CreateService(fx, temp, clock, temp.CreateStore()).TrainAsync(trainer.Id);

        Assert.True(second.Success, string.Join("; ", second.Errors));
        Assert.Equal(50, second.Data!.RecordCount);
        Assert.Equal(first.Data.Accuracy!.Value, second.Data.Accuracy!.Value, 10);
        Assert.False(second.Data.Promoted);
    }

    [Fact]
    public async Task ConcurrentTrainAsync_LeavesExactlyOneActiveLog()
    {
        var dbFile = Path.Combine(Path.GetTempPath(), $"hotjob-ml-concurrent-train-{Guid.NewGuid():N}.db");
        var connectionString = $"Data Source={dbFile}";
        try
        {
            await using var fx = await TestFixture.CreateAsync(sqliteConnectionString: connectionString);
            using var temp = new TempModelDirectory();
            var clock = new FakeTimeProvider(Start);
            var (candidate, resume) = await MatchTestData.CreateCandidateAsync(fx, "concurrent-train@example.com", ("C#", 5));
            var company = await MatchTestData.CreateCompanyAsync(fx);
            var trainer = await fx.SeedUserAsync("trainer-concurrent@example.com", "Str0ng!Pass", AppRoles.Admin);
            var csharp = await MatchTestData.GetOrCreateSkillAsync(fx, "C#");
            var java = await MatchTestData.GetOrCreateSkillAsync(fx, "Java");
            await SeedApplicationsAsync(fx, company.Id, candidate, resume, csharp.Id, ApplicationStatus.Offered, 25);
            await SeedApplicationsAsync(fx, company.Id, candidate, resume, java.Id, ApplicationStatus.Rejected, 25);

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
                service.TrainAsync(trainer.Id),
                second.TrainAsync(trainer.Id));

            Assert.All(results, result => Assert.True(result.Success, string.Join("; ", result.Errors)));

            fx.Db.ChangeTracker.Clear();
            Assert.Equal(2, await fx.Db.ModelTrainingLogs.CountAsync());
            Assert.Equal(1, await fx.Db.ModelTrainingLogs.CountAsync(log => log.IsActive));
            await secondDb.DisposeAsync();
        }
        finally
        {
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
    public void SplitStratified_KeepsSameCandidateOnOneSide()
    {
        var rows = new List<MatchTrainingRow>();
        void Add(int groupId, bool label, int count)
        {
            for (var index = 0; index < count; index++)
            {
                rows.Add(new MatchTrainingRow { GroupId = groupId, Label = label });
            }
        }

        Add(1, true, 6);
        Add(2, false, 6);
        Add(3, true, 3);
        Add(3, false, 3);
        Add(4, true, 4);
        Add(5, false, 4);

        var (train, test) = MatchScoreService.SplitStratified(rows);

        Assert.NotEmpty(train);
        Assert.NotEmpty(test);
        var trainGroups = train.Select(row => row.GroupId).ToHashSet();
        var testGroups = test.Select(row => row.GroupId).ToHashSet();
        Assert.Empty(trainGroups.Intersect(testGroups));
    }

}
