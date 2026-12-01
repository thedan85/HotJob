namespace hotjob.Tests.EmailVerificationTests;

public sealed class ConfirmEmailPageTests
{
    [Fact]
    public void ConfirmationRequiresExplicitButtonAndProvidesRecovery()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "hotjob.slnx")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        var page = File.ReadAllText(Path.Combine(dir!.FullName, "hotjob/Components/Pages/ConfirmEmail.razor"));
        Assert.Contains("@page \"/confirm-email\"", page);
        Assert.Contains("Confirm my email", page);
        Assert.Contains("@onclick=\"ConfirmAsync\"", page);
        Assert.Contains("ConfirmRegistrationAsync", page);
        Assert.DoesNotContain("OnInitialized", page);
        Assert.DoesNotContain("OnParametersSet", page);
        Assert.Contains("href=\"/login\"", page);
        Assert.Contains("resend", page, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("no-referrer", page);
        Assert.Contains("Links expire in", page);
        Assert.Contains("RecoveryOptions.Value.TokenLifetime", page);
    }
}
