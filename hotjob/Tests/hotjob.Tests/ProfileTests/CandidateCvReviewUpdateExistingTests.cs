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

        await page.SelectFileAsync("cv.pdf", PdfBytes);
        await page.EventAsync("ParseAsync", ResumeParseMode.Rules);
        var html = await page.HtmlAsync();
        Assert.Contains("Update existing resume:", html);
        Assert.Contains("limit reached", html);

        page.Draft!.Title = "Tailored CV";
        await page.EventAsync("SaveAsync");
        Assert.Equal(5, page.ResumeCount);
        Assert.Contains("Choose a resume to update in place", await page.HtmlAsync());

        page.SetField("updateResumeId", targetId);
        await page.EventAsync("SaveAsync");

        Assert.Equal(5, page.ResumeCount);
        var stored = await page.StoredAsync(targetId);
        Assert.Equal("Tailored CV", stored!.Title);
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
        page.SetField("updateResumeId", targetId);
        await page.EventAsync("SaveAsync");

        Assert.Equal(1, page.ResumeCount);
        var stored = await page.StoredAsync(targetId);
        Assert.Equal("Rewritten CV", stored!.Title);
    }
}
