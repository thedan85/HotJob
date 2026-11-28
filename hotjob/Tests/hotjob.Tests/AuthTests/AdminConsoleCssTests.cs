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

    private static string ReadSource(string relativePath)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "hotjob.slnx")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        return File.ReadAllText(Path.Combine(directory.FullName, relativePath));
    }
}
