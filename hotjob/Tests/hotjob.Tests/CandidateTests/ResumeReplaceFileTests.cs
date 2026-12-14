using System.Data.Common;
using hotjob.Data;
using hotjob.DTOs.Candidate;
using hotjob.Models.Application;
using hotjob.Models.ML;
using hotjob.Services.Candidate;
using hotjob.Services.Common;
using hotjob.Tests.Support;
using hotjob.Tests.Support.ResumeParsing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace hotjob.Tests.CandidateTests;

/// <summary>
/// Resume lifecycle after the cap: a fresh file replaces structured data via
/// re-parse (never stale skills behind a new FileUrl), update-in-place works
/// at the cap, and a used resume explains the update path instead of a delete.
/// </summary>
public sealed partial class ResumeServiceTests
{
    private sealed class StubResumeParserService(ServiceResult<ParsedResumeDto> result) : IResumeParserService
    {
        public bool IsAiAvailable => false;
        public int Calls { get; private set; }

        public Task<ServiceResult<ParsedResumeDto>> ParseAsync(string? userId, Stream file, string fileName,
            ResumeParseMode mode = ResumeParseMode.Rules, CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult(result);
        }
    }

    private sealed class FailingSaveStorage(ICvFileStorage inner, bool throws) : ICvFileStorage
    {
        public Task<ServiceResult<string>> SaveAsync(
            int candidateId, string? fileName, long length, Stream content, CancellationToken cancellationToken = default) =>
            throws
                ? throw new IOException("storage down")
                : Task.FromResult(ServiceResult<string>.Fail(ServiceErrorType.Conflict, "storage full"));

        public Task<bool> DeleteAsync(string? relativeUrl, CancellationToken cancellationToken = default) =>
            inner.DeleteAsync(relativeUrl, cancellationToken);

        public bool TryResolvePath(string? relativeUrl, out string fullPath) =>
            inner.TryResolvePath(relativeUrl, out fullPath);
    }

    [Fact]
    public async Task ReplaceFileAsync_ReparsesNewFileAndUpdatesStructuredData()
    {
        await using var fx = await TestFixture.CreateAsync();
        using var files = new TestCvDirectory();
        var (userId, _) = await SeedCandidateAsync(fx, "replace-reparse@example.test");
        var oldSkill = await SeedSkillAsync(fx, "OldSkill");
        var newSkill = await SeedSkillAsync(fx, "NewSkill");
        var attachOnly = NewService(fx, files.Root);
        var created = await attachOnly.CreateAsync(userId, FullInput(oldSkill.Id));
        var oldUrl = await UploadPdfAsync(attachOnly, userId, created.Data!.Id);

        var parser = new StubResumeParserService(ServiceResult<ParsedResumeDto>.Ok(new ParsedResumeDto
        {
            Summary = "New parsed summary",
            Educations =
            [
                new(new() { SchoolName = "New University", Major = "Mathematics" },
                    null, null, ResumeParseConfidence.High)
            ],
            WorkExperiences =
            [
                new(new()
                {
                    CompanyName = "NewCo", JobTitle = "Senior Engineer",
                    StartDate = new DateOnly(2024, 1, 1), EndDate = null
                }, true, ResumeParseConfidence.High)
            ],
            Skills =
            [
                new(new() { SkillId = newSkill.Id, YearsOfExperience = 4 },
                    newSkill.Name, ResumeParseConfidence.High),
                // Parser reports no years for a retained skill: saved years stay.
                new(new() { SkillId = oldSkill.Id, YearsOfExperience = 0 },
                    oldSkill.Name, ResumeParseConfidence.High)
            ]
        }));
        var service = NewService(fx, files.Root, parser);
        await using var content = new MemoryStream(ResumeDocumentFactory.Pdf("replacement"));

        var result = await service.ReplaceFileAsync(userId, created.Data.Id, "new.pdf", content.Length, content);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal("Backend CV", result.Data!.Title);
        Assert.Equal("New parsed summary", result.Data.Summary);
        Assert.Equal(2, result.Data.Skills.Count);
        Assert.Equal(4, result.Data.Skills.Single(skill => skill.SkillId == newSkill.Id).YearsOfExperience);
        Assert.Equal(3, result.Data.Skills.Single(skill => skill.SkillId == oldSkill.Id).YearsOfExperience);
        Assert.Equal("New University", Assert.Single(result.Data.Educations).SchoolName);
        var work = Assert.Single(result.Data.WorkExperiences);
        Assert.Equal("NewCo", work.CompanyName);
        Assert.Null(work.EndDate);
        Assert.NotEqual(oldUrl, result.Data.FileUrl);
        Assert.False(File.Exists(files.PathFor(oldUrl)));
        Assert.True(File.Exists(files.PathFor(result.Data.FileUrl!)));

        fx.Db.ChangeTracker.Clear();
        var storedSkills = await fx.Db.ResumeSkills.AsNoTracking().ToListAsync();
        Assert.Equal(2, storedSkills.Count);
        Assert.Equal(4, storedSkills.Single(skill => skill.SkillId == newSkill.Id).YearsOfExperience);
        Assert.Equal(3, storedSkills.Single(skill => skill.SkillId == oldSkill.Id).YearsOfExperience);
        Assert.Equal("New University",
            (await fx.Db.Educations.AsNoTracking().SingleAsync()).SchoolName);
    }

    [Fact]
    public async Task ReplaceFileAsync_ParseFailurePreservesSkillsSummaryAndFile()
    {
        await using var fx = await TestFixture.CreateAsync();
        using var files = new TestCvDirectory();
        var (userId, _) = await SeedCandidateAsync(fx, "replace-fail@example.test");
        var skill = await SeedSkillAsync(fx, "KeptSkill");
        var attachOnly = NewService(fx, files.Root);
        var created = await attachOnly.CreateAsync(userId, FullInput(skill.Id));
        var oldUrl = await UploadPdfAsync(attachOnly, userId, created.Data!.Id);

        var parser = new StubResumeParserService(ServiceResult<ParsedResumeDto>.Fail(
            ServiceErrorType.Validation, "Unreadable CV."));
        var service = NewService(fx, files.Root, parser);
        await using var content = new MemoryStream(ResumeDocumentFactory.Pdf("garbage"));

        var result = await service.ReplaceFileAsync(userId, created.Data.Id, "new.pdf", content.Length, content);

        Assert.False(result.Success);
        Assert.Contains("not changed", result.Errors[0]);
        Assert.Contains("Unreadable CV.", result.Errors);
        Assert.Equal(1, StoredFileCount(files));
        var detail = await attachOnly.GetAsync(userId, created.Data.Id);
        Assert.Equal(oldUrl, detail.Data!.FileUrl);
        Assert.Equal("Five years building APIs.", detail.Data.Summary);
        var kept = Assert.Single(detail.Data.Skills);
        Assert.Equal(skill.Id, kept.SkillId);
        Assert.Equal(3, kept.YearsOfExperience);
        Assert.True(File.Exists(files.PathFor(oldUrl)));
    }

    [Fact]
    public async Task ReplaceFileAsync_ParsedWithoutSkillsFallsBackToExistingSkills()
    {
        await using var fx = await TestFixture.CreateAsync();
        using var files = new TestCvDirectory();
        var (userId, _) = await SeedCandidateAsync(fx, "replace-noskills@example.test");
        var skill = await SeedSkillAsync(fx, "KeptSkill2");
        var attachOnly = NewService(fx, files.Root);
        var created = await attachOnly.CreateAsync(userId, FullInput(skill.Id));
        var oldUrl = await UploadPdfAsync(attachOnly, userId, created.Data!.Id);
        Assert.Equal(1, StoredFileCount(files));

        var parser = new StubResumeParserService(ServiceResult<ParsedResumeDto>.Ok(new ParsedResumeDto
        {
            Summary = "Summary without skills"
        }));
        var service = NewService(fx, files.Root, parser);
        await using var content = new MemoryStream(ResumeDocumentFactory.Pdf("replacement"));

        var result = await service.ReplaceFileAsync(userId, created.Data.Id, "new.pdf", content.Length, content);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal("Summary without skills", result.Data!.Summary);
        Assert.Equal(3, Assert.Single(result.Data.Skills).YearsOfExperience);
        Assert.NotEqual(oldUrl, result.Data.FileUrl);
        Assert.Equal(1, StoredFileCount(files));
        Assert.True(File.Exists(files.PathFor(result.Data.FileUrl!)));
    }

    [Fact]
    public async Task ReplaceFileAsync_ValidationFailureDeletesStoredNewFile()
    {
        await using var fx = await TestFixture.CreateAsync();
        using var files = new TestCvDirectory();
        var (userId, _) = await SeedCandidateAsync(fx, "replace-invalid-skill@example.test");
        var skill = await SeedSkillAsync(fx, "KeptSkill4");
        var attachOnly = NewService(fx, files.Root);
        var created = await attachOnly.CreateAsync(userId, FullInput(skill.Id));
        var oldUrl = await UploadPdfAsync(attachOnly, userId, created.Data!.Id);
        Assert.Equal(1, StoredFileCount(files));

        var parser = new StubResumeParserService(ServiceResult<ParsedResumeDto>.Ok(new ParsedResumeDto
        {
            Skills = [new(new() { SkillId = 999999, YearsOfExperience = 1 }, "Nope", ResumeParseConfidence.High)]
        }));
        var service = NewService(fx, files.Root, parser);
        await using var content = new MemoryStream(ResumeDocumentFactory.Pdf("replacement"));

        var result = await service.ReplaceFileAsync(userId, created.Data.Id, "new.pdf", content.Length, content);

        Assert.False(result.Success);
        Assert.Contains("not changed", result.Errors[0]);
        Assert.Contains("no longer exist", string.Join(" ", result.Errors));
        Assert.Equal(1, StoredFileCount(files));
        var detail = await attachOnly.GetAsync(userId, created.Data.Id);
        Assert.Equal(oldUrl, detail.Data!.FileUrl);
        Assert.Equal(3, Assert.Single(detail.Data.Skills).YearsOfExperience);
        Assert.True(File.Exists(files.PathFor(oldUrl)));
    }

    [Fact]
    public async Task CreateAsync_AtCapThenUpdateExistingSucceeds()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (userId, candidateId) = await SeedCandidateAsync(fx, "cap-update@example.test");
        var service = NewService(fx);
        var firstId = 0;
        for (var index = 1; index <= 5; index++)
        {
            var created = await service.CreateAsync(userId, await SimpleInputAsync(fx, $"CV {index}"));
            Assert.True(created.Success, string.Join("; ", created.Errors));
            firstId = index == 1 ? created.Data!.Id : firstId;
        }

        var sixth = await service.CreateAsync(userId, await SimpleInputAsync(fx, "CV 6"));

        Assert.False(sixth.Success);
        Assert.Equal(ServiceErrorType.Conflict, sixth.ErrorType);
        Assert.Contains("update an existing resume", Assert.Single(sixth.Errors));

        var skill = await SeedSkillAsync(fx, "TailoredSkill");
        var updated = await service.UpdateAsync(userId, firstId, FullInput(skill.Id, "Tailored CV"));

        Assert.True(updated.Success, string.Join("; ", updated.Errors));
        Assert.Equal("Tailored CV", updated.Data!.Title);
        Assert.Equal(5, await fx.Db.Resumes.CountAsync(resume => resume.CandidateId == candidateId));
    }

    [Fact]
    public async Task DeleteAsync_UsedResume_ReturnsUpdateInPlaceGuidance()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (userId, candidateId) = await SeedCandidateAsync(fx, "used-guidance@example.test");
        var service = NewService(fx);
        var resume = await service.CreateAsync(userId, await SimpleInputAsync(fx, "Applied CV"));
        fx.Db.Applications.Add(new Application
        {
            JobPostingId = await SeedJobAsync(fx),
            ResumeId = resume.Data!.Id,
            CandidateId = candidateId,
            CurrentStatus = ApplicationStatus.Pending
        });
        await fx.Db.SaveChangesAsync();

        var result = await service.DeleteAsync(userId, resume.Data.Id);

        Assert.False(result.Success);
        Assert.Equal(ServiceErrorType.Conflict, result.ErrorType);
        var message = Assert.Single(result.Errors);
        Assert.Contains("used to apply", message);
        Assert.Contains("Update this resume in place", message);
        Assert.True(await fx.Db.Resumes.AnyAsync(row => row.Id == resume.Data.Id));
        Assert.True(await fx.Db.Applications.AnyAsync(row => row.ResumeId == resume.Data.Id));
    }

    [Fact]
    public async Task ReplaceFileAsync_PartialParsePreservesExistingSections()
    {
        await using var fx = await TestFixture.CreateAsync();
        using var files = new TestCvDirectory();
        var (userId, _) = await SeedCandidateAsync(fx, "replace-partial@example.test");
        var skill = await SeedSkillAsync(fx, "PartialSkill");
        var attachOnly = NewService(fx, files.Root);
        var created = await attachOnly.CreateAsync(userId, FullInput(skill.Id));
        var oldUrl = await UploadPdfAsync(attachOnly, userId, created.Data!.Id);

        // Parser found skills only: summary, education and experience stay.
        var parser = new StubResumeParserService(ServiceResult<ParsedResumeDto>.Ok(new ParsedResumeDto
        {
            Skills =
            [
                new(new() { SkillId = skill.Id, YearsOfExperience = 6 },
                    skill.Name, ResumeParseConfidence.High)
            ]
        }));
        var service = NewService(fx, files.Root, parser);
        await using var content = new MemoryStream(ResumeDocumentFactory.Pdf("replacement"));

        var result = await service.ReplaceFileAsync(userId, created.Data.Id, "new.pdf", content.Length, content);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal("Five years building APIs.", result.Data!.Summary);
        Assert.Equal("University of Technology", Assert.Single(result.Data.Educations).SchoolName);
        Assert.Equal("Acme", Assert.Single(result.Data.WorkExperiences).CompanyName);
        Assert.Equal(6, Assert.Single(result.Data.Skills).YearsOfExperience);
        Assert.NotEqual(oldUrl, result.Data.FileUrl);
    }

    [Fact]
    public async Task ReplaceFileAsync_OversizedContentBeyondReportedLengthPreservesResume()
    {
        await using var fx = await TestFixture.CreateAsync();
        using var files = new TestCvDirectory();
        var (userId, _) = await SeedCandidateAsync(fx, "replace-oversize@example.test");
        var skill = await SeedSkillAsync(fx, "KeptSkill3");
        var attachOnly = NewService(fx, files.Root);
        var created = await attachOnly.CreateAsync(userId, FullInput(skill.Id));
        var oldUrl = await UploadPdfAsync(attachOnly, userId, created.Data!.Id);

        var parser = new StubResumeParserService(ServiceResult<ParsedResumeDto>.Ok(new ParsedResumeDto
        {
            Skills = [new(new() { SkillId = skill.Id, YearsOfExperience = 9 }, skill.Name, ResumeParseConfidence.High)]
        }));
        var service = NewService(fx, files.Root, parser);
        var oversized = new byte[CvFileStorage.MaxFileSizeBytes + 1];
        "%PDF-1.4 oversized"u8.CopyTo(oversized);
        await using var content = new MemoryStream(oversized);

        // Reported length lies; the bounded read must still reject the file
        // before the parser or storage is touched.
        var result = await service.ReplaceFileAsync(userId, created.Data.Id, "new.pdf", 10, content);

        Assert.False(result.Success);
        Assert.Contains("not changed", result.Errors[0]);
        Assert.Contains("5 MB", string.Join(" ", result.Errors));
        Assert.Equal(0, parser.Calls);
        Assert.Equal(1, StoredFileCount(files));
        var detail = await attachOnly.GetAsync(userId, created.Data.Id);
        Assert.Equal(oldUrl, detail.Data!.FileUrl);
        Assert.Equal(3, Assert.Single(detail.Data.Skills).YearsOfExperience);
        Assert.True(File.Exists(files.PathFor(oldUrl)));
    }

    private static int StoredFileCount(TestCvDirectory files) =>
        Directory.Exists(files.Root)
            ? Directory.GetFiles(files.Root, "*", SearchOption.AllDirectories)
                .Count(path => !string.Equals(Path.GetFileName(path), ".pending-delete.txt", StringComparison.Ordinal))
            : 0;

    private async Task SeedMatchScoreAsync(TestFixture fx, int resumeId)
    {
        fx.Db.MatchScores.Add(new MatchScore
        {
            ResumeId = resumeId,
            JobPostingId = await SeedJobAsync(fx),
            MatchPercentage = 80,
            AlgorithmUsed = MatchScore.CoverageAlgorithm
        });
        await fx.Db.SaveChangesAsync();
    }

    [Fact]
    public async Task ReplaceFileAsync_SkillChangeDeletesMatchScores()
    {
        await using var fx = await TestFixture.CreateAsync();
        using var files = new TestCvDirectory();
        var (userId, _) = await SeedCandidateAsync(fx, "replace-score-drop@example.test");
        var skill = await SeedSkillAsync(fx, "ScoredSkill");
        var attachOnly = NewService(fx, files.Root);
        var created = await attachOnly.CreateAsync(userId, FullInput(skill.Id));
        await SeedMatchScoreAsync(fx, created.Data!.Id);

        var parser = new StubResumeParserService(ServiceResult<ParsedResumeDto>.Ok(new ParsedResumeDto
        {
            Skills = [new(new() { SkillId = skill.Id, YearsOfExperience = 9 }, skill.Name, ResumeParseConfidence.High)]
        }));
        var service = NewService(fx, files.Root, parser);
        await using var content = new MemoryStream(ResumeDocumentFactory.Pdf("replacement"));

        var result = await service.ReplaceFileAsync(userId, created.Data.Id, "new.pdf", content.Length, content);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.False(await fx.Db.MatchScores.AnyAsync(score => score.ResumeId == created.Data.Id));
    }

    [Fact]
    public async Task ReplaceFileAsync_UnchangedSkillsKeepMatchScores()
    {
        await using var fx = await TestFixture.CreateAsync();
        using var files = new TestCvDirectory();
        var (userId, _) = await SeedCandidateAsync(fx, "replace-score-keep@example.test");
        var skill = await SeedSkillAsync(fx, "StableSkill");
        var attachOnly = NewService(fx, files.Root);
        var created = await attachOnly.CreateAsync(userId, FullInput(skill.Id));
        await SeedMatchScoreAsync(fx, created.Data!.Id);

        // Parser reports no years, so the retained 3 years keep skills unchanged.
        var parser = new StubResumeParserService(ServiceResult<ParsedResumeDto>.Ok(new ParsedResumeDto
        {
            Skills = [new(new() { SkillId = skill.Id, YearsOfExperience = 0 }, skill.Name, ResumeParseConfidence.High)]
        }));
        var service = NewService(fx, files.Root, parser);
        await using var content = new MemoryStream(ResumeDocumentFactory.Pdf("replacement"));

        var result = await service.ReplaceFileAsync(userId, created.Data.Id, "new.pdf", content.Length, content);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.True(await fx.Db.MatchScores.AnyAsync(score => score.ResumeId == created.Data.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReplaceFileAsync_StorageSaveFailurePreservesResume(bool throws)
    {
        await using var fx = await TestFixture.CreateAsync();
        using var files = new TestCvDirectory();
        var (userId, _) = await SeedCandidateAsync(fx, throws ? "replace-save-throw@example.test" : "replace-save-fail@example.test");
        var skill = await SeedSkillAsync(fx, "StoredSkill");
        var real = new CvFileStorage(files.Root, NullLogger<CvFileStorage>.Instance);
        var attachOnly = NewService(fx, files.Root);
        var created = await attachOnly.CreateAsync(userId, FullInput(skill.Id));
        var oldUrl = await UploadPdfAsync(attachOnly, userId, created.Data!.Id);

        var parser = new StubResumeParserService(ServiceResult<ParsedResumeDto>.Ok(new ParsedResumeDto
        {
            Summary = "Lost summary",
            Skills = [new(new() { SkillId = skill.Id, YearsOfExperience = 8 }, skill.Name, ResumeParseConfidence.High)]
        }));
        var service = new ResumeService(fx.Db, new FailingSaveStorage(real, throws),
            TimeProvider.System, NullLogger<ResumeService>.Instance, parser);
        await using var content = new MemoryStream(ResumeDocumentFactory.Pdf("replacement"));

        if (throws)
        {
            await Assert.ThrowsAnyAsync<IOException>(() =>
                service.ReplaceFileAsync(userId, created.Data.Id, "new.pdf", content.Length, content));
        }
        else
        {
            var result = await service.ReplaceFileAsync(userId, created.Data.Id, "new.pdf", content.Length, content);
            Assert.False(result.Success);
            Assert.Contains("not changed", result.Errors[0]);
            Assert.Contains("storage full", result.Errors);
        }

        var detail = await attachOnly.GetAsync(userId, created.Data.Id);
        Assert.Equal(oldUrl, detail.Data!.FileUrl);
        Assert.Equal("Five years building APIs.", detail.Data.Summary);
        Assert.Equal(3, Assert.Single(detail.Data.Skills).YearsOfExperience);
        Assert.Single(detail.Data.Educations);
        Assert.Single(detail.Data.WorkExperiences);
        Assert.True(File.Exists(files.PathFor(oldUrl)));
        Assert.Equal(1, StoredFileCount(files));
    }

    private sealed class ThrowOnceOnTransactionStartInterceptor : DbTransactionInterceptor
    {
        private int armed;
        public void Arm() => Interlocked.Exchange(ref armed, 1);
        public override ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
            DbConnection connection, TransactionStartingEventData eventData,
            InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref armed, 0) == 1)
                throw new IOException("begin failed");
            return new ValueTask<InterceptionResult<DbTransaction>>(result);
        }
    }

    private sealed class ThrowOnceOnCommitInterceptor : DbTransactionInterceptor
    {
        private int armed;
        public void Arm() => Interlocked.Exchange(ref armed, 1);
        public override Task TransactionCommittedAsync(
            DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref armed, 0) == 1)
                throw new IOException("commit ambiguous");
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task ReplaceFileAsync_BeginTransactionFailureDeletesStoredFile()
    {
        var connectionString = $"Data Source=replace-begin-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        var interceptor = new ThrowOnceOnTransactionStartInterceptor();
        await using var fx = await TestFixture.CreateAsync(
            services => services.AddDbContext<ApplicationDbContext>(options => options.AddInterceptors(interceptor)),
            connectionString);
        using var files = new TestCvDirectory();
        var (userId, _) = await SeedCandidateAsync(fx, "replace-begin@example.test");
        var skill = await SeedSkillAsync(fx, "BeginSkill");
        var attachOnly = NewService(fx, files.Root);
        var created = await attachOnly.CreateAsync(userId, FullInput(skill.Id));
        var oldUrl = await UploadPdfAsync(attachOnly, userId, created.Data!.Id);
        Assert.Equal(1, StoredFileCount(files));

        interceptor.Arm();
        var parser = new StubResumeParserService(ServiceResult<ParsedResumeDto>.Ok(new ParsedResumeDto
        {
            Skills = [new(new() { SkillId = skill.Id, YearsOfExperience = 8 }, skill.Name, ResumeParseConfidence.High)]
        }));
        var service = NewService(fx, files.Root, parser);
        await using var content = new MemoryStream(ResumeDocumentFactory.Pdf("replacement"));

        var error = await Assert.ThrowsAnyAsync<Exception>(() =>
            service.ReplaceFileAsync(userId, created.Data.Id, "new.pdf", content.Length, content));

        Assert.Contains("begin failed", error.Message);
        Assert.Equal(1, StoredFileCount(files));
        var detail = await attachOnly.GetAsync(userId, created.Data.Id);
        Assert.Equal(oldUrl, detail.Data!.FileUrl);
        Assert.Equal(3, Assert.Single(detail.Data.Skills).YearsOfExperience);
    }

    [Fact]
    public async Task ReplaceFileAsync_CommitThrowsAfterCommitKeepsReferencedFile()
    {
        var connectionString = $"Data Source=replace-commit-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        var interceptor = new ThrowOnceOnCommitInterceptor();
        await using var fx = await TestFixture.CreateAsync(
            services => services.AddDbContext<ApplicationDbContext>(options => options.AddInterceptors(interceptor)),
            connectionString);
        using var files = new TestCvDirectory();
        var (userId, _) = await SeedCandidateAsync(fx, "replace-commit@example.test");
        var skill = await SeedSkillAsync(fx, "CommitSkill");
        var attachOnly = NewService(fx, files.Root);
        var created = await attachOnly.CreateAsync(userId, FullInput(skill.Id));
        var oldUrl = await UploadPdfAsync(attachOnly, userId, created.Data!.Id);

        interceptor.Arm();
        var parser = new StubResumeParserService(ServiceResult<ParsedResumeDto>.Ok(new ParsedResumeDto
        {
            Skills = [new(new() { SkillId = skill.Id, YearsOfExperience = 8 }, skill.Name, ResumeParseConfidence.High)]
        }));
        var service = NewService(fx, files.Root, parser);
        await using var content = new MemoryStream(ResumeDocumentFactory.Pdf("replacement"));

        var error = await Assert.ThrowsAnyAsync<Exception>(() =>
            service.ReplaceFileAsync(userId, created.Data.Id, "new.pdf", content.Length, content));

        Assert.Contains("commit ambiguous", error.Message);
        var detail = await attachOnly.GetAsync(userId, created.Data.Id);
        Assert.NotEqual(oldUrl, detail.Data!.FileUrl);
        Assert.True(File.Exists(files.PathFor(detail.Data!.FileUrl!)));

        // Both files are recorded for recheck; a later operation drains
        // only the now-unreferenced previous file.
        var storage = new CvFileStorage(files.Root, NullLogger<CvFileStorage>.Instance);
        var pending = await storage.ReadPendingRecheckUrlsAsync();
        Assert.Contains(oldUrl, pending);
        Assert.Contains(detail.Data!.FileUrl, pending);
        Assert.Equal(2, StoredFileCount(files));

        var second = await attachOnly.CreateAsync(userId, await SimpleInputAsync(fx, "Second"));
        Assert.True((await attachOnly.DeleteAsync(userId, second.Data!.Id)).Success);

        Assert.False(File.Exists(files.PathFor(oldUrl)));
        Assert.True(File.Exists(files.PathFor(detail.Data!.FileUrl!)));
        Assert.Empty(await storage.ReadPendingRecheckUrlsAsync());
        Assert.Equal(1, StoredFileCount(files));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UpdateAsync_ZeroSkillYears_RespectedUnlessPreserveFlagSet(bool preserve)
    {
        await using var fx = await TestFixture.CreateAsync();
        var (userId, _) = await SeedCandidateAsync(fx, preserve ? "update-preserve@example.test" : "update-explicit@example.test");
        var skill = await SeedSkillAsync(fx, preserve ? "PreserveSkill" : "ExplicitSkill");
        var service = NewService(fx);
        var created = await service.CreateAsync(userId, FullInput(skill.Id));
        var input = FullInput(skill.Id);
        input.Skills[0].YearsOfExperience = 0;

        var result = await service.UpdateAsync(userId, created.Data!.Id, input,
            preserveZeroSkillYears: preserve);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal(preserve ? 3 : 0, Assert.Single(result.Data!.Skills).YearsOfExperience);
    }
}
