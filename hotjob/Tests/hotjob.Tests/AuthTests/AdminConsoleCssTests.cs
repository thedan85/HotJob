namespace hotjob.Tests;

public sealed class AdminConsoleCssTests
{
    [Fact]
    public void AdminStylesheet_LoadsBeforeTheme()
    {
        var app = ReadSource("hotjob/Components/App.razor");
        var adminIndex = app.IndexOf("href=\"css/AdminConsole.css\"", StringComparison.Ordinal);
        var themeIndex = app.IndexOf("href=\"css/Theme.css\"", StringComparison.Ordinal);

        Assert.True(adminIndex >= 0);
        Assert.True(themeIndex >= 0);
        Assert.True(adminIndex < themeIndex);
    }

    [Fact]
    public void AdminStyles_AreNamespacedAndUseThemeTokens()
    {
        var css = ReadSource("hotjob/wwwroot/css/AdminConsole.css");

        Assert.Contains(".admin-shell", css);
        Assert.Contains(".admin-nav-link.active", css);
        Assert.Contains("--hj-", css);
        Assert.Contains("@media (prefers-reduced-motion: reduce)", css);
    }

    [Fact]
    public void AdminTableRegion_IsKeyboardScrollable()
    {
        var css = ReadSource("hotjob/wwwroot/css/AdminConsole.css");

        Assert.Contains(".admin-table-region {", css);
        Assert.Contains("overflow-x: auto", css);
    }

    private static readonly string[] TablePages =
    [
        "AdminAccounts.razor", "AdminCompanies.razor", "AdminEmployers.razor",
        "AdminJobs.razor", "AdminReviews.razor", "AdminAuditLogs.razor", "AdminModel.razor"
    ];

    private static readonly string[] PagedPages =
    [
        "AdminAccounts.razor", "AdminCompanies.razor", "AdminEmployers.razor",
        "AdminJobs.razor", "AdminReviews.razor", "AdminAuditLogs.razor"
    ];

    [Fact]
    public void EveryAdminTable_HasKeyboardScrollRegion()
    {
        foreach (var page in TablePages)
        {
            var source = ReadSource($"hotjob/Components/Pages/Admin/{page}");
            Assert.Contains("class=\"admin-table-region\"", source);
            Assert.Contains("role=\"region\"", source);
            Assert.Contains("tabindex=\"0\"", source);
            Assert.Contains("aria-label=", source);
            Assert.DoesNotContain("style=\"overflow-x:auto\"", source);
        }
    }

    [Fact]
    public void EveryAdminTable_HasEmptyStateRow()
    {
        foreach (var page in TablePages)
        {
            var source = ReadSource($"hotjob/Components/Pages/Admin/{page}");
            Assert.Contains("admin-empty-row", source);
        }
    }

    [Fact]
    public void AdminPaging_MarksCurrentPage()
    {
        foreach (var page in PagedPages)
        {
            var source = ReadSource($"hotjob/Components/Pages/Admin/{page}");
            Assert.Contains("aria-current=\"page\"", source);
            Assert.Contains("disabled=\"@(", source);
        }
    }

    [Fact]
    public void MobileSidebar_HidesContentWhenClosed()
    {
        var css = ReadSource("hotjob/wwwroot/css/AdminConsole.css");
        var start = css.IndexOf("@media (max-width: 1024px)", StringComparison.Ordinal);
        Assert.True(start >= 0);
        var end = css.IndexOf("\n}", start, StringComparison.Ordinal);
        Assert.True(end > start);
        var media = css[start..end];

        Assert.Contains(".admin-sidebar {", media);
        Assert.Contains("visibility: hidden", media);
        Assert.Contains(".admin-sidebar.is-open {", media);
        Assert.Contains("visibility: visible", media);
    }

    [Fact]
    public void SignOutRetry_HasTouchTargetSize()
    {
        var css = ReadSource("hotjob/wwwroot/css/AdminConsole.css");
        var start = css.IndexOf(".admin-sign-out-retry {", StringComparison.Ordinal);
        Assert.True(start >= 0);
        var end = css.IndexOf('}', start);
        Assert.True(end > start);
        var rule = css[start..end];

        Assert.Contains("min-height: 44px", rule);
    }

    [Fact]
    public void AdminTables_DoNotForcePageHorizontalScroll()
    {
        var css = ReadSource("hotjob/wwwroot/css/AdminConsole.css");

        Assert.Contains(".admin-content .workspace > *", css);
        Assert.Contains("min-width: 0", css);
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
