using hotjob.Components.Pages.Admin;
using hotjob.Models.Billing;
using hotjob.Models.Users;
using hotjob.Tests.Support;
using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;

namespace hotjob.Tests.AdminTests;

/// <summary>Switching a company's plan warns that remaining time is not carried over.</summary>
public sealed class AdminCompanyPlanWarningTests
{
    private static async Task<(TestFixture Fx, int CompanyId)> SeedAsync(string currentPlanCode)
    {
        var fx = await TestFixture.CreateAsync();
        fx.Db.Plans.AddRange(
            new Plan { Code = "FREE", Name = "Free", Audience = PlanAudience.Employer, Price = 0, JobQuota = 3, DurationDays = 30, IsActive = true, SortOrder = 0 },
            new Plan { Code = "BASIC", Name = "Basic", Audience = PlanAudience.Employer, Price = 100, JobQuota = 5, DurationDays = 30, IsActive = true, SortOrder = 0 },
            new Plan { Code = "PRO", Name = "Pro", Audience = PlanAudience.Employer, Price = 300, JobQuota = 20, DurationDays = 30, IsActive = true, SortOrder = 0 });
        await fx.Db.SaveChangesAsync();

        var current = await fx.Db.Plans.SingleAsync(plan => plan.Code == currentPlanCode);
        var company = new CompanyProfile
        {
            CompanyName = "Warn Co",
            Status = CompanyStatus.Approved,
            PlanId = current.Id,
            PlanExpiresAt = currentPlanCode == "FREE" ? null : DateTime.UtcNow.AddDays(10)
        };
        fx.Db.CompanyProfiles.Add(company);
        await fx.Db.SaveChangesAsync();
        fx.Db.ChangeTracker.Clear();
        return (fx, company.Id);
    }

    private static async Task<string> RenderDetailAsync(TestFixture fx, int companyId)
    {
        await using var ui = await AuthUiTestContext.CreateAsync(new AuthUiOptions
        {
            Fixture = fx,
            Roles = ["Admin"]
        });
        await ui.RenderAsync(
            typeof(AdminCompanyDetail),
            ParameterView.FromDictionary(new Dictionary<string, object?> { ["CompanyId"] = companyId }));
        return await ui.HtmlAsync();
    }

    [Fact]
    public async Task SwitchingToADifferentPlan_ShowsWarning()
    {
        // Default grant selection is BASIC (cheapest first); the company is on PRO.
        var (fx, companyId) = await SeedAsync("PRO");
        await using var fxOwner = fx;

        var html = await RenderDetailAsync(fx, companyId);

        Assert.Contains("Switching plans starts the new plan now", html);
        Assert.Contains("is not carried over", html);
    }

    [Fact]
    public async Task KeepingTheSamePlan_NoWarning()
    {
        var (fx, companyId) = await SeedAsync("BASIC");
        await using var fxOwner = fx;

        var html = await RenderDetailAsync(fx, companyId);

        Assert.DoesNotContain("is not carried over", html);
    }

    [Fact]
    public async Task SwitchingFromFreePlan_NoWarning()
    {
        var (fx, companyId) = await SeedAsync("FREE");
        await using var fxOwner = fx;

        var html = await RenderDetailAsync(fx, companyId);

        Assert.DoesNotContain("is not carried over", html);
    }
}
