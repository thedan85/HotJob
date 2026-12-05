using hotjob.Components.Pages.BecomeEmployerPage;
using hotjob.Data;
using hotjob.Models.Users;
using hotjob.Services.Authentication;
using hotjob.Tests.Support;

namespace hotjob.Tests;

public sealed class BecomeEmployerPageTests
{
    private static async Task<string> WaitForHtmlContaining(AuthUiTestContext ui, string expected)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (true)
        {
            var html = await ui.HtmlAsync();
            if (html.Contains(expected, StringComparison.Ordinal))
                return html;
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException($"Rendered output never contained '{expected}'. Last output: {html[..Math.Min(600, html.Length)]}");
            await Task.Delay(100);
        }
    }

    private static void SignInAs(AuthUiTestContext ui, TestFixture fixture, ApplicationUser user, string role)
    {
        var accessToken = fixture.TokenService.CreateAccessToken(user, [role], out var expires);
        Assert.True(ui.Provider.SignIn(new AuthTokens(accessToken, expires, "", DateTime.UtcNow,
            user.Id, user.Email!, [role])));
    }

    [Fact]
    public async Task DirectLoadThenSignIn_LoadsCompaniesToJoin()
    {
        await using var fixture = await TestFixture.CreateAsync();
        fixture.Db.CompanyProfiles.Add(new CompanyProfile
        {
            CompanyName = "Acme Corp",
            Status = CompanyStatus.Approved,
            IsActive = true
        });
        await fixture.Db.SaveChangesAsync();
        var user = await fixture.SeedUserAsync("joiner@example.com");

        var ui = await AuthUiTestContext.CreateAsync(new AuthUiOptions { Fixture = fixture });
        await using var context = ui;
        await ui.RenderAsync(typeof(BecomeEmployerPage));

        // Session resolves after first render (the direct-load/deep-link case).
        SignInAs(ui, fixture, user, AppRoles.Candidate);

        var html = await WaitForHtmlContaining(ui, "Acme Corp");
        Assert.Contains("Select a company", html);
    }

    [Fact]
    public async Task DirectLoadThenSignInAsEmployer_ShowsAlreadyEmployerNotice()
    {
        await using var fixture = await TestFixture.CreateAsync();
        var user = await fixture.SeedUserAsync("already-employer@example.com", role: AppRoles.Employer);

        var ui = await AuthUiTestContext.CreateAsync(new AuthUiOptions { Fixture = fixture });
        await using var context = ui;
        await ui.RenderAsync(typeof(BecomeEmployerPage));

        SignInAs(ui, fixture, user, AppRoles.Employer);

        var html = await WaitForHtmlContaining(ui, "already an employer");
        Assert.Contains("Go to My Jobs", html);
    }
}