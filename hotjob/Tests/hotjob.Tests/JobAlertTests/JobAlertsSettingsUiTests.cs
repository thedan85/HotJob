using hotjob.Components.Pages;
using hotjob.Tests.Support;

namespace hotjob.Tests;

public sealed class JobAlertsSettingsUiTests
{
    [Fact]
    public async Task SettingsToggle_RendersCompactCheckboxWithoutLiteralRazorCode()
    {
        await using var ui = await AuthUiTestContext.CreateAsync(new AuthUiOptions
        {
            Roles = ["Candidate"],
            UserId = "candidate-1",
            JobAlertService = new StubJobAlertService()
        });
        await ui.RenderAsync(typeof(JobAlerts));

        var html = await ui.HtmlAsync();

        Assert.Contains("Receive job alerts", html);
        Assert.DoesNotContain("@if", html);
        Assert.DoesNotContain("isSavingAlerts", html);
        Assert.Contains("class=\"ja-toggle\"", html);
        Assert.Contains("type=\"checkbox\"", html);
    }

    [Fact]
    public void SettingsToggle_HasScopedCheckboxSizing()
    {
        var css = ReadSource("hotjob/wwwroot/css/JobAlerts.css");

        Assert.Contains(".ja-toggle input[type=", css);
        Assert.Contains("width: 18px", css);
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
