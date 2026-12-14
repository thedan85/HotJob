using hotjob.DTOs.Candidate;
using hotjob.Tests.Support;
using Microsoft.EntityFrameworkCore;

namespace hotjob.Tests;

/// <summary>
/// Parse-save must stay reachable at the resume cap: choosing "Update
/// existing resume" saves the reviewed draft into that resume via
/// UpdateAsync instead of creating a sixth row or dead-ending.
/// </summary>
public sealed class CandidateCvReviewUpdateExistingTests
{
    private static readonly byte[] PdfBytes = "%PDF-1.4 test cv bytes"u8.ToArray();

    [Fact]
    public async Task Save_AtCap_UpdatesExistingResumeFromParsedReview()
    {
        await using var page = await ReviewPage.CreateAsync(new ReviewOptions { ExistingResumeCount = 5 });
        Assert.Equal(5, page.ResumeCount);
        var targetId = await page.Fixture.Db.Resumes.AsNoTracking()
            .OrderBy(row => row.Id).Select(row => row.Id).FirstAsync();
        var targetSkillId = await page.Fixture.Db.Skills.AsNoTracking()
            .Where(row => row.Name == "C#").Select(row => row.Id).FirstAsync();
        page.Fixture.Db.ResumeSkills.Add(new hotjob.Models.Resume.ResumeSkill
        {
            ResumeId = targetId, SkillId = targetSkillId, YearsOfExperience = 7
        });
        await page.Fixture.Db.SaveChangesAsync();
        var beforePrimary = await page.Fixture.Db.Resumes.AsNoTracking()
            .OrderBy(row => row.Id).Select(row => new { row.Id, row.IsPrimary, row.CreatedAt }).ToListAsync();

        await page.SelectFileAsync("cv.pdf", PdfBytes);
        await page.EventAsync("ParseAsync", ResumeParseMode.Rules);
        var html = await page.HtmlAsync();
        Assert.Contains("Update existing resume:", html);
        Assert.Contains("limit reached", html);

        page.Draft!.Title = "Tailored CV";
        page.Draft.Skills[0].YearsOfExperience = 0;
        await page.EventAsync("SaveAsync");
        Assert.Equal(5, page.ResumeCount);
        Assert.Contains("Choose a resume to update in place", await page.HtmlAsync());

        page.SetField("updateResumeId", targetId);
        await page.EventAsync("SaveAsync");

        Assert.Equal(5, page.ResumeCount);
        var stored = await page.StoredAsync(targetId);
        Assert.Equal("Tailored CV", stored!.Title);
        // Parser-year 0 in the draft must not reset the saved 7 years.
        Assert.Equal(7, Assert.Single(stored.Skills).YearsOfExperience);
        var afterPrimary = await page.Fixture.Db.Resumes.AsNoTracking()
            .OrderBy(row => row.Id).Select(row => new { row.Id, row.IsPrimary, row.CreatedAt }).ToListAsync();
        Assert.Equal(beforePrimary, afterPrimary);
        Assert.True(afterPrimary.Single(row => row.Id == targetId).IsPrimary);
        Assert.False(afterPrimary.First(row => row.Id != targetId).IsPrimary);
        Assert.Contains("updated", Assert.Single(page.SavedMessages), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Save_ChoosingExistingResume_BelowCapUpdatesInsteadOfCreating()
    {
        await using var page = await ReviewPage.CreateAsync(new ReviewOptions { ExistingResumeCount = 1 });
        Assert.Equal(1, page.ResumeCount);
        var targetId = await page.Fixture.Db.Resumes.AsNoTracking().Select(row => row.Id).FirstAsync();

        await page.SelectFileAsync("cv.pdf", PdfBytes);
        await page.EventAsync("ParseAsync", ResumeParseMode.Rules);
        Assert.Contains("Create new resume", await page.HtmlAsync());

        page.Draft!.Title = "Rewritten CV";
        var target = await page.Fixture.Db.Resumes.FindAsync(targetId);
        target!.FileUrl = "/uploads/cv/1/old.pdf";
        await page.Fixture.Db.SaveChangesAsync();
        page.SetField("attachOriginal", false);
        page.SetField("updateResumeId", targetId);
        await page.EventAsync("SaveAsync");

        Assert.Equal(1, page.ResumeCount);
        var stored = await page.StoredAsync(targetId);
        Assert.Equal("Rewritten CV", stored!.Title);
        Assert.Contains("previously attached file was kept", Assert.Single(page.SavedMessages));
        Assert.Equal("/uploads/cv/1/old.pdf", stored.FileUrl);
    }

    [Fact]
    public async Task Save_UpdateTargetDeletedConcurrently_ClearsSelectionAndNotifiesParent()
    {
        await using var page = await ReviewPage.CreateAsync(new ReviewOptions { ExistingResumeCount = 1 });
        var targetId = await page.Fixture.Db.Resumes.AsNoTracking().Select(row => row.Id).FirstAsync();

        var resume = await page.Fixture.Db.Resumes.FindAsync(targetId);
        page.Fixture.Db.Resumes.Remove(resume!);
        await page.Fixture.Db.SaveChangesAsync();
        page.Fixture.Db.ChangeTracker.Clear();

        await page.SelectFileAsync("cv.pdf", PdfBytes);
        await page.EventAsync("ParseAsync", ResumeParseMode.Rules);
        page.Draft!.Title = "Orphaned CV";
        page.SetField("updateResumeId", targetId);
        await page.EventAsync("SaveAsync");

        Assert.Equal(0, page.GetField<int>("updateResumeId"));
        Assert.Equal(1, page.ExistingChangedCount);
        Assert.Contains("no longer exists", await page.HtmlAsync());
        Assert.Empty(page.SavedMessages);
        Assert.Equal(0, page.ResumeCount);
    }

    [Fact]
    public async Task ParametersSet_ClearsSelectionAbsentFromExistingResumes()
    {
        await using var page = await ReviewPage.CreateAsync(new ReviewOptions { ExistingResumeCount = 1 });
        page.SetField("updateResumeId", 999999);

        await page.EventAsync("OnParametersSet");

        Assert.Equal(0, page.GetField<int>("updateResumeId"));
    }
}
