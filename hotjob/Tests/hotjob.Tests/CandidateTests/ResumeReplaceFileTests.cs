using hotjob.DTOs.Candidate;
using hotjob.Models.Application;
using hotjob.Services.Candidate;
using hotjob.Services.Common;
using hotjob.Tests.Support;
using hotjob.Tests.Support.ResumeParsing;
using Microsoft.EntityFrameworkCore;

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

        public Task<ServiceResult<ParsedResumeDto>> ParseAsync(string? userId, Stream file, string fileName,
            ResumeParseMode mode = ResumeParseMode.Rules, CancellationToken ct = default) =>
            Task.FromResult(result);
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
        var detail = await attachOnly.GetAsync(userId, created.Data.Id);
        Assert.Equal(oldUrl, detail.Data!.FileUrl);
        Assert.Equal("Five years building APIs.", detail.Data.Summary);
        var kept = Assert.Single(detail.Data.Skills);
        Assert.Equal(skill.Id, kept.SkillId);
        Assert.Equal(3, kept.YearsOfExperience);
        Assert.True(File.Exists(files.PathFor(oldUrl)));
    }

    [Fact]
    public async Task ReplaceFileAsync_ParsedWithoutSkillsPreservesExistingData()
    {
        await using var fx = await TestFixture.CreateAsync();
        using var files = new TestCvDirectory();
        var (userId, _) = await SeedCandidateAsync(fx, "replace-noskills@example.test");
        var skill = await SeedSkillAsync(fx, "KeptSkill2");
        var attachOnly = NewService(fx, files.Root);
        var created = await attachOnly.CreateAsync(userId, FullInput(skill.Id));
        var oldUrl = await UploadPdfAsync(attachOnly, userId, created.Data!.Id);

        var parser = new StubResumeParserService(ServiceResult<ParsedResumeDto>.Ok(new ParsedResumeDto
        {
            Summary = "Summary without skills"
        }));
        var service = NewService(fx, files.Root, parser);
        await using var content = new MemoryStream(ResumeDocumentFactory.Pdf("replacement"));

        var result = await service.ReplaceFileAsync(userId, created.Data.Id, "new.pdf", content.Length, content);

        Assert.False(result.Success);
        Assert.Contains("not changed", result.Errors[0]);
        Assert.Contains("At least one skill is required.", result.Errors);
        var detail = await attachOnly.GetAsync(userId, created.Data.Id);
        Assert.Equal(oldUrl, detail.Data!.FileUrl);
        Assert.Equal("Five years building APIs.", detail.Data.Summary);
        Assert.Equal(skill.Id, Assert.Single(detail.Data.Skills).SkillId);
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
}
