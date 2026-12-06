using hotjob.Components.Layout;
using hotjob.Tests.Support;

namespace hotjob.Tests;

public sealed class AdminLayoutTests
{
    // Discover routes from the source so a newly added admin page cannot silently
    // fall back to MainLayout and lose the sidebar (the original bug this guards).
    private static IEnumerable<string> AdminPages()
    {
        var directory = new DirectoryInfo(Path.Combine(RepoRoot().FullName, "hotjob/Components/Pages/Admin"));
        Assert.True(directory.Exists);
        return directory.EnumerateFiles("*.razor")
            .Where(file => File.ReadAllText(file.FullName).Contains("@page \"/admin"))
            .Select(file => file.Name);
    }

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
        foreach (var page in AdminPages())
        {
            var source = ReadSource($"hotjob/Components/Pages/Admin/{page}");
            Assert.Contains("@layout Layout.AdminLayout", source);
            Assert.Contains("@rendermode InteractiveServer", source);
            Assert.Contains("Roles=\"Admin\"", source);
        }
    }

    private static DirectoryInfo RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "hotjob.slnx")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        return directory;
    }

    private static string ReadSource(string relativePath) =>
        File.ReadAllText(Path.Combine(RepoRoot().FullName, relativePath));
}
