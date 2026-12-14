using hotjob.Components.Pages;
using hotjob.Data;
using hotjob.Models.Billing;
using hotjob.Models.Users;
using hotjob.Tests.Support;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web.HtmlRendering;
using Microsoft.AspNetCore.Components.HtmlRendering.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Reflection;

namespace hotjob.Tests.BillingTests;

/// <summary>Payment result page must reflect the stored payment, never the unverified query.</summary>
public sealed class PaymentResultPageTests
{
    private static async Task<(int CompanyId, int PlanId)> SeedShapeAsync(TestFixture fx)
    {
        var company = new CompanyProfile { CompanyName = $"Co {Guid.NewGuid():N}", Status = CompanyStatus.Approved };
        var plan = new Plan { Code = Plan.StarterCode, Name = "Starter", Price = 500_000m, DurationDays = 30 };
        fx.Db.CompanyProfiles.Add(company);
        fx.Db.Plans.Add(plan);
        await fx.Db.SaveChangesAsync();
        return (company.Id, plan.Id);
    }

    [Fact]
    public async Task PendingPayment_SpoofedSuccessQuery_RendersFailureWithStoredAmount()
    {
        await using var fx = await TestFixture.CreateAsync();
        var user = await fx.SeedUserAsync("payer@example.com", "Str0ng!Pass1", AppRoles.Employer);
        var (companyId, planId) = await SeedShapeAsync(fx);
        fx.Db.Payments.Add(new Payment
        {
            PayerUserId = user.Id, CompanyProfileId = companyId, PlanId = planId,
            Purpose = PaymentPurpose.EmployerPlan,
            Amount = 500_000,
            Status = PaymentStatus.Pending,
            CreatedAt = DateTime.UtcNow,
            VnpTxnRef = "HJPENDING001"
        });
        await fx.Db.SaveChangesAsync();
        fx.Db.ChangeTracker.Clear();

        await using var ui = await PaymentResultUi.CreateAsync(
            fx.Db, "http://localhost/payment/result?status=success&amount=999&purpose=Forged&txnRef=HJPENDING001");
        await ui.SettleAsync();
        var html = await ui.HtmlAsync();

        Assert.DoesNotContain("your purchase is active", html);
        Assert.Contains("We could not confirm this payment.", html);
        Assert.Contains("500,000 VND", html);
        Assert.DoesNotContain("Forged", html);
    }

    [Fact]
    public async Task PaidPayment_RendersSuccessFromStoredStatus()
    {
        await using var fx = await TestFixture.CreateAsync();
        var user = await fx.SeedUserAsync("paid@example.com", "Str0ng!Pass1", AppRoles.Employer);
        var (companyId, planId) = await SeedShapeAsync(fx);
        fx.Db.Payments.Add(new Payment
        {
            PayerUserId = user.Id, CompanyProfileId = companyId, PlanId = planId,
            Purpose = PaymentPurpose.EmployerPlan,
            Amount = 500_000,
            Status = PaymentStatus.Paid,
            CreatedAt = DateTime.UtcNow,
            PaidAt = DateTime.UtcNow,
            VnpTxnRef = "HJPAID000001"
        });
        await fx.Db.SaveChangesAsync();
        fx.Db.ChangeTracker.Clear();

        await using var ui = await PaymentResultUi.CreateAsync(
            fx.Db, "http://localhost/payment/result?status=failed&txnRef=HJPAID000001");
        await ui.SettleAsync();
        var html = await ui.HtmlAsync();

        Assert.Contains("your purchase is active", html);
    }

    private sealed class PaymentResultUi(
        ServiceProvider services, PageRenderer renderer, HtmlRootComponent root) : IAsyncDisposable
    {
        public static async Task<PaymentResultUi> CreateAsync(ApplicationDbContext db, string uri)
        {
            var collection = new ServiceCollection();
            collection.AddLogging();
            collection.AddSingleton(db);
            collection.AddSingleton<NavigationManager>(new PageNavigation(uri));
            var txnRef = uri.Split('?', 2).Skip(1).FirstOrDefault()?.Split('&')
                .Select(part => part.Split('=', 2))
                .FirstOrDefault(part => part[0] == "txnRef")?[1];
            collection.AddSingleton<IComponentActivator>(new PageActivator(txnRef));
            var services = collection.BuildServiceProvider();
            var renderer = new PageRenderer(services, services.GetRequiredService<ILoggerFactory>());
            var root = await renderer.Dispatcher.InvokeAsync(
                () => renderer.BeginRenderingComponent(typeof(PaymentResult), ParameterView.Empty));
            return new(services, renderer, root);
        }

        public Task SettleAsync() => root.QuiescenceTask.WaitAsync(TimeSpan.FromSeconds(10));
        public Task<string> HtmlAsync() => renderer.Dispatcher.InvokeAsync(root.ToHtmlString);

        public async ValueTask DisposeAsync()
        {
            await ((IAsyncDisposable)renderer).DisposeAsync();
            await services.DisposeAsync();
        }
    }

    // Direct rendering bypasses the Router, which normally supplies [SupplyParameterFromQuery]
    // values; preset TxnRef on the instance before its lifecycle runs.
    private sealed class PageActivator(string? txnRef) : IComponentActivator
    {
        public IComponent CreateInstance(Type type)
        {
            var component = (IComponent)Activator.CreateInstance(type)!;
            if (component is PaymentResult page && txnRef is not null)
            {
                page.GetType().GetProperty("TxnRef", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .SetValue(page, txnRef);
            }

            return component;
        }
    }

    private sealed class PageRenderer(IServiceProvider services, ILoggerFactory loggerFactory)
        : StaticHtmlRenderer(services, loggerFactory)
    {
        protected override IComponent ResolveComponentForRenderMode(
            Type componentType, int? parentComponentId, IComponentActivator componentActivator,
            IComponentRenderMode renderMode) => componentActivator.CreateInstance(componentType);
    }

    private sealed class PageNavigation : NavigationManager
    {
        public PageNavigation(string uri) => Initialize("http://localhost/", uri);
        protected override void NavigateToCore(string uri, bool forceLoad) =>
            throw new InvalidOperationException("Rendering must not navigate.");
    }
}
