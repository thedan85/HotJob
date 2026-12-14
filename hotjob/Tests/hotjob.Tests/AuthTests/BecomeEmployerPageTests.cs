using System.Reflection;
using hotjob.Components.Pages.BecomeEmployerPage;
using hotjob.Data;
using hotjob.DTOs.Authentication;
using hotjob.Models.Users;
using hotjob.Services.Authentication;
using hotjob.Services.Common;
using hotjob.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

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

    private static async Task WaitForFieldAsync<T>(
        AuthUiTestContext ui, BecomeEmployerPage page, string field, Func<T, bool> predicate)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (true)
        {
            try
            {
                await ui.Dispatcher.InvokeAsync(() => { }).WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (TimeoutException)
            {
                // Dispatcher busy with an in-flight load; fall through and poll the field.
            }

            var value = ui.GetField<T>(page, field);
            if (value is not null && predicate(value))
                return;
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException($"Field '{field}' never matched. Last value: {value}");
            await Task.Delay(50);
        }
    }

    /// <summary>
    /// The harness registers one shared gate for the rendered circuit; the
    /// pending-initialization test holds it (reflection only reads the
    /// harness's service provider — the shared fixture itself is untouched).
    /// </summary>
    private static CircuitDbGate GateOf(AuthUiTestContext ui)
    {
        var servicesField = typeof(AuthUiTestContext)
            .GetField("services", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(servicesField);
        var services = (IServiceProvider)servicesField!.GetValue(ui)!;
        return services.GetRequiredService<CircuitDbGate>();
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
    public async Task DirectLoadThenSignIn_LoadsAllCompanyPages()
    {
        await using var fixture = await TestFixture.CreateAsync();
        for (var i = 1; i <= 21; i++)
        {
            fixture.Db.CompanyProfiles.Add(new CompanyProfile
            {
                CompanyName = $"Company {i:00}",
                Status = CompanyStatus.Approved,
                IsActive = true
            });
        }

        await fixture.Db.SaveChangesAsync();
        var user = await fixture.SeedUserAsync("joiner-many@example.com");

        var ui = await AuthUiTestContext.CreateAsync(new AuthUiOptions { Fixture = fixture });
        await using var context = ui;
        await ui.RenderAsync(typeof(BecomeEmployerPage));
        SignInAs(ui, fixture, user, AppRoles.Candidate);

        // Page size is 20: the 21st company only appears if later pages load too.
        var html = await WaitForHtmlContaining(ui, "Company 21");
        Assert.Contains("Company 01", html);
    }

    [Fact]
    public async Task CompanyModeCards_RenderBothOptionsAndSwitchFields()
    {
        await using var fixture = await TestFixture.CreateAsync();
        fixture.Db.CompanyProfiles.Add(new CompanyProfile
        {
            CompanyName = "Acme Corp",
            Status = CompanyStatus.Approved,
            IsActive = true
        });
        await fixture.Db.SaveChangesAsync();
        var user = await fixture.SeedUserAsync("company-cards@example.com");

        var ui = await AuthUiTestContext.CreateAsync(new AuthUiOptions
        {
            Fixture = fixture,
            Roles = [AppRoles.Candidate],
            UserId = user.Id
        });
        await using var context = ui;
        await ui.RenderAsync(typeof(BecomeEmployerPage));

        var html = await WaitForHtmlContaining(ui, "Join an existing company");
        Assert.Contains("Create a new company", html);
        Assert.Contains("be-choice-card", html);
        Assert.Contains("Select a company", html);

        var page = ui.Single<BecomeEmployerPage>();
        await ui.InvokeAsync(page, "OnCompanyModeChanged", true);
        await ui.InvokeAsync(page, "StateHasChanged");
        html = await WaitForHtmlContaining(ui, "Company name");
        Assert.DoesNotContain("Select a company", html);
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

    [Fact]
    public async Task UnauthenticatedVisitor_ShowsSignInPromptWithoutSubmitForm()
    {
        await using var fixture = await TestFixture.CreateAsync();
        var ui = await AuthUiTestContext.CreateAsync(new AuthUiOptions { Fixture = fixture });
        await using var context = ui;
        await ui.RenderAsync(typeof(BecomeEmployerPage));

        var html = await ui.HtmlAsync();
        Assert.Contains("/login", html);
        Assert.Contains("sign in", html);
        Assert.DoesNotContain("submit-button", html);
    }

    [Fact]
    public async Task SessionAlreadyRestored_LoadsCompaniesWithoutPostRenderSignIn()
    {
        await using var fixture = await TestFixture.CreateAsync();
        fixture.Db.CompanyProfiles.Add(new CompanyProfile
        {
            CompanyName = "Acme Corp",
            Status = CompanyStatus.Approved,
            IsActive = true
        });
        await fixture.Db.SaveChangesAsync();
        var user = await fixture.SeedUserAsync("restored@example.com");

        var ui = await AuthUiTestContext.CreateAsync(new AuthUiOptions
        {
            Fixture = fixture,
            Roles = [AppRoles.Candidate],
            UserId = user.Id
        });
        await using var context = ui;
        await ui.RenderAsync(typeof(BecomeEmployerPage));

        var html = await WaitForHtmlContaining(ui, "Acme Corp");
        Assert.Contains("Select a company", html);
        Assert.DoesNotContain("Loading your employer upgrade", html);
    }

    [Fact]
    public async Task SubmitBeforeSignIn_SetsFriendlyMessageAndCreatesNothing()
    {
        await using var fixture = await TestFixture.CreateAsync();
        var user = await fixture.SeedUserAsync("eager@example.com");

        var ui = await AuthUiTestContext.CreateAsync(new AuthUiOptions { Fixture = fixture });
        await using var context = ui;
        await ui.RenderAsync(typeof(BecomeEmployerPage));
        var page = ui.Single<BecomeEmployerPage>();
        ui.GetField<UpgradeToEmployerRequest>(page, "form")!.FullName = "Eager Person";

        await ui.InvokeAsync(page, "SubmitAsync");

        var message = ui.GetField<string>(page, "message");
        Assert.NotNull(message);
        Assert.Contains("sign in again", message);
        Assert.False(await fixture.Db.Employers.AnyAsync(e => e.UserId == user.Id));
    }

    [Fact]
    public async Task DirectLoadThenSubmit_NewCompany_CreatesOwnerEmployerAndNavigates()
    {
        await using var fixture = await TestFixture.CreateAsync();
        var user = await fixture.SeedUserAsync("founder@example.com");

        var ui = await AuthUiTestContext.CreateAsync(new AuthUiOptions { Fixture = fixture });
        await using var context = ui;
        await ui.RenderAsync(typeof(BecomeEmployerPage));
        SignInAs(ui, fixture, user, AppRoles.Candidate);
        await WaitForHtmlContaining(ui, "Full name");

        var page = ui.Single<BecomeEmployerPage>();
        var form = ui.GetField<UpgradeToEmployerRequest>(page, "form")!;
        form.FullName = "Founder Person";
        form.Position = "CTO";
        form.CompanyName = "New Startup";
        ui.SetField(page, "createNewCompany", true);

        await ui.InvokeAsync(page, "SubmitAsync");

        Assert.Equal("/employer/jobs", ui.Navigation.Destination);
        var employer = await fixture.Db.Employers
            .Include(e => e.Company)
            .SingleAsync(e => e.UserId == user.Id);
        Assert.True(employer.IsOwner);
        Assert.Equal(MembershipStatus.Active, employer.MembershipStatus);
        Assert.Equal("New Startup", employer.Company.CompanyName);
        Assert.Equal(CompanyStatus.Pending, employer.Company.Status);
        Assert.True(await fixture.UserManager.IsInRoleAsync(user, AppRoles.Employer));
        Assert.True(await fixture.UserManager.IsInRoleAsync(user, AppRoles.Candidate));
    }

    [Fact]
    public async Task DirectLoadThenSubmit_JoinExistingCompany_CreatesPendingMembership()
    {
        await using var fixture = await TestFixture.CreateAsync();
        var company = new CompanyProfile
        {
            CompanyName = "Acme Corp",
            Status = CompanyStatus.Approved,
            IsActive = true
        };
        fixture.Db.CompanyProfiles.Add(company);
        await fixture.Db.SaveChangesAsync();
        var user = await fixture.SeedUserAsync("joiner-submit@example.com");

        var ui = await AuthUiTestContext.CreateAsync(new AuthUiOptions { Fixture = fixture });
        await using var context = ui;
        await ui.RenderAsync(typeof(BecomeEmployerPage));
        SignInAs(ui, fixture, user, AppRoles.Candidate);
        await WaitForHtmlContaining(ui, "Acme Corp");

        var page = ui.Single<BecomeEmployerPage>();
        var form = ui.GetField<UpgradeToEmployerRequest>(page, "form")!;
        form.FullName = "Joiner Person";
        form.CompanyProfileId = company.Id;

        await ui.InvokeAsync(page, "SubmitAsync");

        Assert.Equal("/employer/jobs", ui.Navigation.Destination);
        var employer = await fixture.Db.Employers.SingleAsync(e => e.UserId == user.Id);
        Assert.False(employer.IsOwner);
        Assert.Equal(MembershipStatus.Pending, employer.MembershipStatus);
        Assert.Equal(company.Id, employer.CompanyProfileId);
        Assert.True(await fixture.UserManager.IsInRoleAsync(user, AppRoles.Employer));
    }

    [Fact]
    public async Task SubmitWithoutCompany_ShowsVisibleErrorAndCreatesNothing()
    {
        await using var fixture = await TestFixture.CreateAsync();
        var user = await fixture.SeedUserAsync("no-company@example.com");

        var ui = await AuthUiTestContext.CreateAsync(new AuthUiOptions { Fixture = fixture });
        await using var context = ui;
        await ui.RenderAsync(typeof(BecomeEmployerPage));
        SignInAs(ui, fixture, user, AppRoles.Candidate);
        await WaitForHtmlContaining(ui, "Full name");

        var page = ui.Single<BecomeEmployerPage>();
        var form = ui.GetField<UpgradeToEmployerRequest>(page, "form")!;
        form.FullName = "No Company";
        form.CompanyProfileId = null;
        form.CompanyName = null;

        await ui.InvokeAsync(page, "SubmitAsync");

        var html = await ui.HtmlAsync();
        Assert.Contains("form-message", html);
        Assert.Contains("Select an existing company or provide a company name.", html);
        Assert.False(await fixture.Db.Employers.AnyAsync(e => e.UserId == user.Id));
        Assert.Null(ui.Navigation.Destination);
    }

    [Fact]
    public async Task RepeatedAuthenticationNotification_DoesNotReloadPageData()
    {
        await using var fixture = await TestFixture.CreateAsync();
        fixture.Db.CompanyProfiles.Add(new CompanyProfile
        {
            CompanyName = "Acme Corp",
            Status = CompanyStatus.Approved,
            IsActive = true
        });
        await fixture.Db.SaveChangesAsync();
        var user = await fixture.SeedUserAsync("repeat@example.com");

        var ui = await AuthUiTestContext.CreateAsync(new AuthUiOptions { Fixture = fixture });
        await using var context = ui;
        await ui.RenderAsync(typeof(BecomeEmployerPage));
        SignInAs(ui, fixture, user, AppRoles.Candidate);
        await WaitForHtmlContaining(ui, "Acme Corp");

        var page = ui.Single<BecomeEmployerPage>();
        var form = ui.GetField<UpgradeToEmployerRequest>(page, "form")!;
        form.FullName = "Edited Name";

        // A second notification for the same session (e.g. a token refresh)
        // must not re-run initialization and overwrite the edited form.
        SignInAs(ui, fixture, user, AppRoles.Candidate);
        await WaitForHtmlContaining(ui, "Edited Name");

        Assert.Equal("Edited Name", form.FullName);
        Assert.True(ui.GetField<bool>(page, "hasLoaded"));
    }

    [Fact]
    public async Task ChangedUserWithoutSignOut_ReloadsForNewCandidate()
    {
        await using var fixture = await TestFixture.CreateAsync();
        fixture.Db.CompanyProfiles.Add(new CompanyProfile
        {
            CompanyName = "Acme Corp",
            Status = CompanyStatus.Approved,
            IsActive = true
        });
        await fixture.Db.SaveChangesAsync();
        var first = await fixture.SeedUserAsync("first-user@example.com");
        var second = await fixture.SeedUserAsync("second-user@example.com");

        var ui = await AuthUiTestContext.CreateAsync(new AuthUiOptions { Fixture = fixture });
        await using var context = ui;
        await ui.RenderAsync(typeof(BecomeEmployerPage));
        SignInAs(ui, fixture, first, AppRoles.Candidate);
        await WaitForHtmlContaining(ui, "Acme Corp");
        var page = ui.Single<BecomeEmployerPage>();
        await WaitForFieldAsync<string>(ui, page, "loadedFor", v => v == $"{first.Id}|False");

        // No sign-out: the circuit identity is simply replaced.
        SignInAs(ui, fixture, second, AppRoles.Candidate);

        await WaitForFieldAsync<string>(ui, page, "loadedFor", v => v == $"{second.Id}|False");
        Assert.Equal(second.Id, ui.GetField<string>(page, "userId"));
        Assert.True(ui.GetField<bool>(page, "hasLoaded"));
    }

    [Fact]
    public async Task DeactivatedEmployerProfile_ShowsUpgradeFormInsteadOfNotice()
    {
        await using var fixture = await TestFixture.CreateAsync();
        var company = new CompanyProfile { CompanyName = "Old Co", Status = CompanyStatus.Approved };
        fixture.Db.CompanyProfiles.Add(company);
        await fixture.Db.SaveChangesAsync();
        var user = await fixture.SeedUserAsync("deactivated-employer@example.com");
        fixture.Db.Employers.Add(new Employer
        {
            UserId = user.Id,
            CompanyProfileId = company.Id,
            FullName = "Former Employer",
            MembershipStatus = MembershipStatus.Active,
            IsActive = false,
            DeactivatedByAdminId = "admin-1"
        });
        await fixture.Db.SaveChangesAsync();

        var ui = await AuthUiTestContext.CreateAsync(new AuthUiOptions { Fixture = fixture });
        await using var context = ui;
        await ui.RenderAsync(typeof(BecomeEmployerPage));
        SignInAs(ui, fixture, user, AppRoles.Employer);

        var page = ui.Single<BecomeEmployerPage>();
        await WaitForFieldAsync<string>(ui, page, "loadedFor", v => v == $"{user.Id}|True");
        var html = await WaitForHtmlContaining(ui, "Full name");
        Assert.DoesNotContain("already an employer", html);
    }

    [Fact]
    public async Task ChangedRoleForSameUser_ShowsAlreadyEmployerNotice()
    {
        await using var fixture = await TestFixture.CreateAsync();
        var user = await fixture.SeedUserAsync("role-change@example.com");

        var ui = await AuthUiTestContext.CreateAsync(new AuthUiOptions { Fixture = fixture });
        await using var context = ui;
        await ui.RenderAsync(typeof(BecomeEmployerPage));
        SignInAs(ui, fixture, user, AppRoles.Candidate);
        await WaitForHtmlContaining(ui, "Full name");
        var page = ui.Single<BecomeEmployerPage>();
        await WaitForFieldAsync<string>(ui, page, "loadedFor", v => v == $"{user.Id}|False");

        // Same user, Employer role now present (no sign-out in between).
        SignInAs(ui, fixture, user, AppRoles.Employer);

        var html = await WaitForHtmlContaining(ui, "already an employer");
        Assert.Contains("Go to My Jobs", html);
        await WaitForFieldAsync<string>(ui, page, "loadedFor", v => v == $"{user.Id}|True");
    }

    [Fact]
    public async Task AuthReplacementDuringPendingInitialization_LoadsReplacementEmployer()
    {
        await using var fixture = await TestFixture.CreateAsync();
        var candidate = await fixture.SeedUserAsync("pending-candidate@example.com");
        var employer = await fixture.SeedUserAsync("pending-employer@example.com", role: AppRoles.Employer);

        var ui = await AuthUiTestContext.CreateAsync(new AuthUiOptions { Fixture = fixture });
        await using var context = ui;
        await ui.RenderAsync(typeof(BecomeEmployerPage));
        var page = ui.Single<BecomeEmployerPage>();

        // Hold the circuit gate so the first identity's load stays pending
        // (blocked before its first database call) while the session is
        // replaced underneath it.
        var gate = GateOf(ui);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holding = gate.RunAsync(async () =>
        {
            entered.TrySetResult();
            await release.Task;
        });
        await entered.Task;
        try
        {
            SignInAs(ui, fixture, candidate, AppRoles.Candidate);
            await WaitForFieldAsync<bool>(ui, page, "isInitializing", v => v);

            SignInAs(ui, fixture, employer, AppRoles.Employer);
            // Give the replacement notification its chance to be recorded
            // while the first load is still pending at the gate.
            for (var i = 0; i < 5; i++)
            {
                await Task.Delay(50);
                try
                {
                    await ui.Dispatcher.InvokeAsync(() => { }).WaitAsync(TimeSpan.FromSeconds(1));
                }
                catch (TimeoutException)
                {
                }
            }
        }
        finally
        {
            release.TrySetResult();
        }

        await holding;
        var html = await WaitForHtmlContaining(ui, "already an employer");
        Assert.DoesNotContain("Loading your employer upgrade", html);
        await WaitForFieldAsync<string>(ui, page, "loadedFor", v => v == $"{employer.Id}|True");
        Assert.True(ui.GetField<bool>(page, "hasLoaded"));
    }

    [Fact]
    public async Task SubmitRefusesWhenLoadedForDoesNotMatchCurrentIdentity()
    {
        await using var fixture = await TestFixture.CreateAsync();
        var user = await fixture.SeedUserAsync("stale-load@example.com");

        var ui = await AuthUiTestContext.CreateAsync(new AuthUiOptions { Fixture = fixture });
        await using var context = ui;
        await ui.RenderAsync(typeof(BecomeEmployerPage));
        SignInAs(ui, fixture, user, AppRoles.Candidate);
        await WaitForHtmlContaining(ui, "Full name");
        var page = ui.Single<BecomeEmployerPage>();
        await WaitForFieldAsync<string>(ui, page, "loadedFor", v => v == $"{user.Id}|False");

        // Simulate page data completed for a different identity than the
        // one now signed in: submit must refuse instead of upgrading the
        // current user with the stale load's form state.
        ui.SetField(page, "loadedFor", "different-user|False");
        var form = ui.GetField<UpgradeToEmployerRequest>(page, "form")!;
        form.FullName = "Should Not Submit";
        form.CompanyName = "Nope Co";

        await ui.InvokeAsync(page, "SubmitAsync");

        var message = ui.GetField<string>(page, "message");
        Assert.NotNull(message);
        Assert.Contains("finish loading", message);
        Assert.False(await fixture.Db.Employers.AnyAsync(e => e.UserId == user.Id));
        Assert.Null(ui.Navigation.Destination);
    }
}