namespace hotjob.Tests;

public sealed class InterviewsLayoutCssTests
{
    [Fact]
    public void ApplicantQueue_UsesShrinkableGridTrack()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "hotjob.slnx")))
            directory = directory.Parent;

        Assert.NotNull(directory);
        var css = File.ReadAllText(Path.Combine(directory.FullName, "hotjob/wwwroot/css/EmployerInterviews.css"));
        var start = css.IndexOf(".ei-applicant-list {", StringComparison.Ordinal);
        Assert.True(start >= 0);
        var end = css.IndexOf('}', start);
        Assert.True(end > start);
        Assert.Contains("grid-template-columns: minmax(0, 1fr)", css[start..end]);
    }
}
