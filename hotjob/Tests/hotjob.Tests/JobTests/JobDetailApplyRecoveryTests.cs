namespace hotjob.Tests.JobTests;

/// <summary>Source guards for the apply panel's error/retry structure (the page needs
/// several circuit services, so these check the markup contract directly).</summary>
public sealed class JobDetailApplyRecoveryTests
{
    [Fact]
    public void ApplyError_DoesNotHideTheFormAndOffersRetry()
    {
        var source = ReadSource("hotjob/Components/Pages/JobDetail.razor");

        var errorBranch = source.IndexOf("@if (!string.IsNullOrWhiteSpace(applyError))", StringComparison.Ordinal);
        var form = source.IndexOf("@bind=\"coverLetter\"", StringComparison.Ordinal);
        var retry = source.IndexOf("RetryApplyAsync", StringComparison.Ordinal);

        Assert.True(errorBranch > 0);
        Assert.True(form > errorBranch, "The apply form must remain available after a failed submit.");
        Assert.True(retry > 0);
        Assert.Contains("Try again", source);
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
