using hotjob.Components;
using hotjob.Components.Layout;
using hotjob.DTOs.Authentication;
using hotjob.Services.Authentication;
using hotjob.Tests.Support;
using Microsoft.JSInterop;

namespace hotjob.Tests;

public sealed class AdminNavigationUiTests
{
    private static readonly DateTime FixedExpiry = new(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static AuthApiResult Success(params string[] roles) => new()
    {
        Ok = true,
        Status = 200,
        Data = new AuthResponse("access", FixedExpiry, "user-1", "auth@example.test", roles)
    };

    private static async Task<(AuthUiTestContext Ui, AdminNav Component)> RenderNavAsync(
        string[]? roles = null,
        string uri = "http://localhost/admin",
        Func<string, object?[]?, Task<AuthApiResult>>? handler = null)
    {
        var ui = await AuthUiTestContext.CreateAsync(new AuthUiOptions
        {
            Roles = roles,
            Uri = uri,
            JavaScript = new AuthJavaScript
            {
                Handler = handler ?? ((_, _) => Task.FromResult(new AuthApiResult { Ok = false, Status = 401 }))
            }
        });
        await ui.RenderAsync(typeof(AdminNav));
        return (ui, ui.Single<AdminNav>());
    }

    [Fact]
    public async Task AdminRole_SeesOnlyManagementLinks()
    {
        var (ui, _) = await RenderNavAsync(roles: ["Admin"]);
        await using var context = ui;

        var html = await ui.HtmlAsync();
        foreach (var href in new[]
                 {
                     "admin", "admin/accounts", "admin/companies", "admin/employers",
                     "admin/jobs", "admin/reviews", "admin/audit-logs", "admin/notifications", "admin/model"
                 })
        {
            Assert.Contains($"href=\"{href}\"", html);
        }

        foreach (var forbidden in new[]
                 {
                     "href=\"companies\"", "href=\"it-jobs\"", "href=\"become-employer\"",
                     "href=\"my-applications\"", "href=\"employer/jobs\"", "Become an employer"
                 })
        {
            Assert.DoesNotContain(forbidden, html);
        }
    }

    [Fact]
    public async Task NonAdminRole_DoesNotSeeManagementLinks()
    {
        var (ui, _) = await RenderNavAsync(roles: ["Candidate"]);
        await using var context = ui;

        var html = await ui.HtmlAsync();
        Assert.DoesNotContain("href=\"admin/accounts\"", html);
        Assert.DoesNotContain("href=\"admin/model\"", html);
        Assert.DoesNotContain("aria-label=\"Admin navigation\"", html);
    }

    [Fact]
    public async Task FirstRender_BootstrapsSessionFromMe()
    {
        var (ui, component) = await RenderNavAsync(
            handler: (_, _) => Task.FromResult(Success("Admin")));
        await using var context = ui;

        await ui.AfterRenderAsync(component);

        Assert.Equal(1, ui.JavaScript.SessionChecks);
        Assert.True(ui.Session.IsAuthenticated);
    }

    [Fact]
    public async Task FirstRender_OnLoginPage_SkipsMe()
    {
        var (ui, component) = await RenderNavAsync(uri: "http://localhost/login");
        await using var context = ui;

        await ui.AfterRenderAsync(component);

        Assert.Equal(0, ui.JavaScript.SessionChecks);
    }

    [Fact]
    public async Task LogoutSuccess_ClearsProviderAndForcesDocumentNavigation()
    {
        var (ui, component) = await RenderNavAsync(
            roles: ["Admin"],
            handler: (_, _) => Task.FromResult(new AuthApiResult { Ok = true, Status = 204 }));
        await using var context = ui;

        await ui.InvokeAsync(component, "SignOutAsync");

        Assert.False(ui.Session.IsAuthenticated);
        Assert.Equal("/", ui.Navigation.Destination);
        Assert.True(ui.Navigation.ForceLoad);
        Assert.Equal(1, ui.JavaScript.LogoutCalls);
    }

    [Fact]
    public async Task Logout500_PreservesSessionAndShowsRetry()
    {
        var (ui, component) = await RenderNavAsync(
            roles: ["Admin"],
            handler: (_, _) => Task.FromResult(new AuthApiResult { Ok = false, Status = 500 }));
        await using var context = ui;

        await ui.InvokeAsync(component, "SignOutAsync");

        Assert.True(ui.Session.IsAuthenticated);
        Assert.Null(ui.Navigation.Destination);
        var html = await ui.HtmlAsync();
        Assert.Contains("role=\"alert\"", html);
        Assert.Contains("Try again", html);
    }

    [Fact]
    public async Task MenuToggle_ReportsExpandedStateToAssistiveTechnology()
    {
        var (ui, component) = await RenderNavAsync(roles: ["Admin"]);
        await using var context = ui;

        Assert.Contains("aria-expanded=\"false\"", await ui.HtmlAsync());

        await ui.InvokeAsync(component, "ToggleMenu");
        Assert.Contains("aria-expanded=\"true\"", await ui.HtmlAsync());
    }

    [Fact]
    public async Task AdminNav_AriaControlsTargetsRenderedMenu()
    {
        var (ui, _) = await RenderNavAsync(roles: ["Admin"]);
        await using var context = ui;

        var html = await ui.HtmlAsync();
        Assert.Contains("aria-controls=\"admin-menu\"", html);
        Assert.Contains("id=\"admin-menu\"", html);
    }

    [Fact]
    public void MobileToggle_IsRenderedOutsideSidebar()
    {
        var razor = ReadSource("hotjob/Components/Layout/AdminNav.razor");
        var asideStart = razor.IndexOf("<aside", StringComparison.Ordinal);
        var asideEnd = razor.IndexOf("</aside>", StringComparison.Ordinal);
        Assert.True(asideStart >= 0 && asideEnd > asideStart);

        Assert.DoesNotContain("admin-nav-toggle", razor[asideStart..asideEnd]);
        Assert.Contains("class=\"admin-nav-toggle\"", razor[..asideStart]);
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
