using hotjob.Components.Pages;
using hotjob.Data;
using hotjob.Tests.Support;

namespace hotjob.Tests;

public sealed class AccountSecurityPageTests
{
    [Theory]
    [InlineData(AppRoles.Candidate)]
    [InlineData(AppRoles.Employer)]
    [InlineData(AppRoles.Admin)]
    public async Task SecurityPage_ForAnyRole_ShowsEmailAndPasswordSections(string role)
    {
        await using var fixture = await TestFixture.CreateAsync();
        var user = role == AppRoles.Candidate
            ? (await MatchTestData.CreateCandidateAsync(fixture, $"security-{role.ToLowerInvariant()}@example.com")).Candidate.User
            : await fixture.SeedUserAsync($"security-{role.ToLowerInvariant()}@example.com", role: role);
        if (role == AppRoles.Employer)
        {
            var company = new hotjob.Models.Users.CompanyProfile
            {
                CompanyName = "Security Co",
                Status = hotjob.Models.Users.CompanyStatus.Approved
            };
            fixture.Db.CompanyProfiles.Add(company);
            await fixture.Db.SaveChangesAsync();
            fixture.Db.Employers.Add(new hotjob.Models.Users.Employer
            {
                UserId = user.Id,
                CompanyProfileId = company.Id,
                FullName = "Security Employer",
                IsOwner = true,
                MembershipStatus = hotjob.Models.Users.MembershipStatus.Active
            });
            await fixture.Db.SaveChangesAsync();
        }

        var ui = await AuthUiTestContext.CreateAsync(new AuthUiOptions
        {
            Fixture = fixture,
            Roles = [role],
            UserId = user.Id
        });
        await using var context = ui;
        await ui.RenderAsync(typeof(AccountSecurity));

        var html = await ui.HtmlAsync();
        Assert.Contains("Change password", html);
        Assert.Contains("Change email", html);
        // Pure admins have no profile row: the page falls back to the token email claim,
        // which the shared harness issues as auth@example.test.
        Assert.Contains(role == AppRoles.Admin ? "auth@example.test" : user.Email!, html);
    }
}