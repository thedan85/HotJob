using hotjob.Components.Pages;
using hotjob.Components.Pages.Admin;
using hotjob.Components.Pages.Employer;
using hotjob.Tests.Support;

namespace hotjob.Tests.AuthTests;

/// <summary>Signed-in users with the wrong role get role-aware copy, not a sign-in prompt.</summary>
public sealed class WrongRoleCopyTests
{
    private static async Task<string> RenderAsync(Type componentType, string[]? roles)
    {
        await using var ui = await AuthUiTestContext.CreateAsync(
            roles is null ? new AuthUiOptions() : new AuthUiOptions { Roles = roles });
        await ui.RenderAsync(componentType);
        return await ui.HtmlAsync();
    }

    [Fact]
    public async Task Premium_EmployerSeesWrongRoleCopy()
    {
        var html = await RenderAsync(typeof(Premium), ["Employer"]);

        Assert.Contains("You are signed in as an employer", html);
        Assert.Contains("This page is for candidate accounts", html);
        Assert.Contains("/employer/jobs", html);
    }

    [Fact]
    public async Task Premium_AnonymousSeesSignInPrompt()
    {
        var html = await RenderAsync(typeof(Premium), null);

        Assert.Contains("sign in", html);
        Assert.Contains("candidate account", html);
        Assert.DoesNotContain("You are signed in as", html);
    }

    [Fact]
    public async Task Billing_CandidateSeesWrongRoleCopy()
    {
        var html = await RenderAsync(typeof(Billing), ["Candidate"]);

        Assert.Contains("You are signed in as a candidate", html);
        Assert.Contains("This page is for employer accounts", html);
    }

    [Fact]
    public async Task Billing_AnonymousSeesSignInPrompt()
    {
        var html = await RenderAsync(typeof(Billing), null);

        Assert.Contains("Sign in with an employer account", html);
        Assert.DoesNotContain("You are signed in as", html);
    }

    [Fact]
    public async Task AdminDashboard_CandidateSeesWrongRoleCopy()
    {
        var html = await RenderAsync(typeof(AdminDashboard), ["Candidate"]);

        Assert.Contains("You are signed in as a candidate", html);
        Assert.Contains("This page is for administrator accounts", html);
    }

    [Fact]
    public async Task AdminDashboard_AnonymousSeesSignInPrompt()
    {
        var html = await RenderAsync(typeof(AdminDashboard), null);

        Assert.Contains("Sign in with an administrator account", html);
        Assert.DoesNotContain("You are signed in as", html);
    }
}
