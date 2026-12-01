using hotjob.Components.Layout;
using hotjob.Tests.Support;

namespace hotjob.Tests;

public sealed class AdminLayoutTests
{
    private static readonly string[] AdminPages =
    [
        "AdminDashboard.razor",
        "AdminAccounts.razor",
        "AdminCompanies.razor",
        "AdminEmployers.razor",
        "AdminJobs.razor",
        "AdminReviews.razor",
        "AdminAuditLogs.razor",
        "AdminNotifications.razor",
        "AdminModel.razor"
    ];

    [Fact]
    public async Task AdminLayout_HasSkipLinkAndNoJobSeekerFooter()
    {
        var ui = await AuthUiTestContext.CreateAsync(new AuthUiOptions { Roles = ["Admin"] });
        await using var context = ui;
        await ui.RenderAsync(typeof(AdminLayout));

        var html = await ui.HtmlAsync();
        Assert.Contains("class=\"skip-link\"", html);
        Assert.Contains("href=\"#main-content\"", html);
        Assert.Contains("id=\"main-content\"", html);
        Assert.Contains("class=\"admin-shell\"", html);
        Assert.DoesNotContain("class=\"site-footer\"", html);
    }

    [Fact]
    public void EveryAdminPage_OptsIntoAdminLayout()
    {
        foreach (var page in AdminPages)
        {
            var source = ReadSource($"hotjob/Components/Pages/Admin/{page}");
            Assert.Contains("@layout Layout.AdminLayout", source);
            Assert.Contains("@rendermode InteractiveServer", source);
            Assert.Contains("Roles=\"Admin\"", source);
        }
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
