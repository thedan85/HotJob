using System.Runtime.CompilerServices;

namespace hotjob.Tests.JobTests;

/// <summary>The job board's canonical route is /jobs; the legacy /it-jobs URL redirects to it.</summary>
public sealed class JobRouteTests
{
    [Fact]
    public void JobBoardPage_IsServedAtJobs_NotItJobs()
    {
        var jobs = ReadSource("hotjob/Components/Pages/Jobs.razor");

        Assert.Contains("@page \"/jobs\"", jobs);
        Assert.DoesNotContain("@page \"/it-jobs\"", jobs);
    }

    [Fact]
    public void Components_DoNotLinkToLegacyItJobsRoute()
    {
        var componentsDir = new DirectoryInfo(Path.Combine(RepoRoot(), "hotjob", "Components"));
        foreach (var file in componentsDir.EnumerateFiles("*.razor", SearchOption.AllDirectories))
        {
            Assert.True(!File.ReadAllText(file.FullName).Contains("it-jobs", StringComparison.Ordinal),
                $"{file.Name} still references the legacy /it-jobs route.");
        }
    }

    [Fact]
    public void Program_RedirectsLegacyItJobsToJobsPreservingQuery()
    {
        var program = ReadSource("hotjob/Program.cs");

        Assert.Contains("MapGet(\"/it-jobs\"", program);
        Assert.Contains("\"/jobs{context.Request.QueryString.Value}\"", program);
    }

    [Fact]
    public void JobForm_UsesTaxonomyPickersNotRawIds()
    {
        var jobs = ReadSource("hotjob/Components/Pages/Employer/Jobs.razor");

        Assert.DoesNotContain("Category ids", jobs);
        Assert.DoesNotContain("Skills as id", jobs);
        Assert.Contains("ToggleCategory", jobs);
        Assert.Contains("@onclick=\"AddSkill\"", jobs);
    }

    [Fact]
    public void JobsPage_RouteLoadsUseCircuitDbGate()
    {
        var jobs = File.ReadAllText(Path.Combine(
            Path.GetDirectoryName(SourceFile())!, "..", "..", "..", "..",
            "hotjob", "Components", "Pages", "Jobs.razor"));
        var start = jobs.IndexOf("protected override async Task OnParametersSetAsync()", StringComparison.Ordinal);
        var end = jobs.IndexOf("private async Task LoadMatchScoresAsync()", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        var body = jobs[start..end];
        Assert.DoesNotContain("await JobService.", body);
        Assert.Contains("CircuitDbGate.RunAsync", body);
    }

    private static string SourceFile([CallerFilePath] string path = "") => path;

    private static string ReadSource(string relativePath) =>
        File.ReadAllText(Path.Combine(RepoRoot(), relativePath));

    private static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "hotjob.slnx")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        return directory.FullName;
    }
}
