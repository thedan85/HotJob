using System.Data.Common;
using hotjob.Data;
using hotjob.DTOs.Admin;
using hotjob.Models.Admin;
using hotjob.Models.Billing;
using hotjob.Models.Job;
using hotjob.Models.Users;
using hotjob.Services.Admin;
using hotjob.Services.Billing;
using hotjob.Services.Common;
using hotjob.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace hotjob.Tests.AdminTests;

/// <summary>Admin phase 2: payment list, plan catalogue editing and manual grants.</summary>
public sealed class AdminBillingTests
{
    private const string AdminEmail = "moderator@example.com";
    private const string Secret = "test-hash-secret";
    private static readonly DateTimeOffset Now = new(2026, 11, 27, 8, 0, 0, TimeSpan.Zero);
    private static DateTime NowUtc => Now.UtcDateTime;

    private sealed record Harness(TestFixture Fx, FakeTimeProvider Clock, AdminBillingService Service, string AdminId) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Fx.DisposeAsync();
    }

    private static async Task<Harness> CreateAsync()
    {
        var fx = await TestFixture.CreateAsync();
        await DatabaseSeeder.SeedAsync(fx.Db, NullLogger.Instance);
        var admin = await fx.SeedUserAsync(AdminEmail, role: AppRoles.Admin);
        fx.SignInAdminOnCircuit(admin.Id, AdminEmail);
        var clock = new FakeTimeProvider(Now);
        var service = new AdminBillingService(
            fx.Db,
            fx.CreateAuditService(),
            Options.Create(new BillingOptions { FeaturedDays = 7 }),
            new VnPayService(Options.Create(new VnPayOptions())),
            NullLogger<AdminBillingService>.Instance,
            clock);
        return new Harness(fx, clock, service, admin.Id);
    }

    private static Task<Plan> PlanAsync(TestFixture fx, string code) =>
        fx.Db.Plans.AsNoTracking().SingleAsync(plan => plan.Code == code);

    private static UpdatePlanRequest RequestFrom(Plan plan) => new()
    {
        Name = plan.Name,
        Price = plan.Price,
        JobQuota = plan.JobQuota,
        DurationDays = plan.DurationDays,
        IsActive = plan.IsActive,
        SortOrder = plan.SortOrder
    };

    // ------------------------------------------------------------------ A2.1 payments

    [Fact]
    public async Task ListPayments_FiltersAndShowsRelatedRecords()
    {
        await using var h = await CreateAsync();
        var fx = h.Fx;
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var owner = await MatchTestData.CreateEmployerAsync(fx, company.Id, "owner@acme.test");
        var (candidate, _) = await MatchTestData.CreateCandidateAsync(fx, "cand@example.com");
        var job = await MatchTestData.CreateJobAsync(fx, company.Id, [], title: "Backend");
        var starter = await PlanAsync(fx, Plan.StarterCode);
        var premium = await PlanAsync(fx, Plan.PremiumMonthlyCode);
        fx.Db.Payments.AddRange(
            new Payment { PayerUserId = owner.UserId, CompanyProfileId = company.Id, PlanId = starter.Id, Purpose = PaymentPurpose.EmployerPlan, Amount = 500_000, Status = PaymentStatus.Paid, CreatedAt = NowUtc.AddDays(-10), PaidAt = NowUtc.AddDays(-10), VnpTxnRef = "HJPLAN0001", VnpResponseCode = "00" },
            new Payment { PayerUserId = owner.UserId, CompanyProfileId = company.Id, JobPostingId = job.Id, Purpose = PaymentPurpose.EmployerFeatured, Amount = 200_000, Status = PaymentStatus.Failed, CreatedAt = NowUtc.AddDays(-2), VnpTxnRef = "HJFEAT0001", VnpResponseCode = "24" },
            new Payment { PayerUserId = candidate.UserId, CandidateId = candidate.Id, PlanId = premium.Id, Purpose = PaymentPurpose.CandidatePremium, Amount = 99_000, Status = PaymentStatus.Pending, CreatedAt = NowUtc.AddDays(-1), VnpTxnRef = "HJPREM0001" });
        await fx.Db.SaveChangesAsync();

        async Task<string[]> RefsAsync(AdminPaymentQuery query) =>
            (await h.Service.ListPaymentsAsync(query)).Data!.Items.Select(p => p.VnpTxnRef).ToArray();

        Assert.Equal(["HJPREM0001", "HJFEAT0001", "HJPLAN0001"], await RefsAsync(new AdminPaymentQuery()));
        Assert.Equal(["HJFEAT0001"], await RefsAsync(new AdminPaymentQuery { Status = PaymentStatus.Failed }));
        Assert.Equal(["HJPREM0001"], await RefsAsync(new AdminPaymentQuery { Purpose = PaymentPurpose.CandidatePremium }));
        Assert.Equal(["HJFEAT0001"], await RefsAsync(new AdminPaymentQuery { FromUtc = NowUtc.AddDays(-3), ToUtc = NowUtc.AddDays(-1) }));
        Assert.Equal(["HJPLAN0001"], await RefsAsync(new AdminPaymentQuery { Search = "plan0001" }));
        Assert.Equal(["HJPREM0001"], await RefsAsync(new AdminPaymentQuery { Search = "CAND@" }));

        var rows = (await h.Service.ListPaymentsAsync(new AdminPaymentQuery())).Data!.Items;
        var featured = rows.Single(p => p.VnpTxnRef == "HJFEAT0001");
        Assert.Equal(("Backend", company.CompanyName, "24", "owner@acme.test"), (featured.JobTitle, featured.CompanyName, featured.VnpResponseCode, featured.PayerEmail));
        var premiumRow = rows.Single(p => p.VnpTxnRef == "HJPREM0001");
        Assert.Equal((premium.Name, candidate.FullName, candidate.UserId), (premiumRow.PlanName, premiumRow.CandidateName, premiumRow.CandidateUserId));
        Assert.All(rows, row => Assert.False(row.IsManualGrant));
    }

    // ------------------------------------------------------------------ A2.2 plans

    [Fact]
    public async Task UpdatePlan_ChangesEditableFields_AndAudits()
    {
        await using var h = await CreateAsync();
        var starter = await PlanAsync(h.Fx, Plan.StarterCode);

        var result = await h.Service.UpdatePlanAsync(starter.Id, new UpdatePlanRequest
        {
            Name = "  Starter Plus ",
            Price = 650_000,
            JobQuota = 8,
            DurationDays = 45,
            IsActive = true,
            SortOrder = 3
        });

        Assert.True(result.Success, string.Join("; ", result.Errors));
        var updated = await PlanAsync(h.Fx, Plan.StarterCode);
        Assert.Equal(("Starter Plus", 650_000m, 8, 45, 3), (updated.Name, updated.Price, updated.JobQuota, updated.DurationDays, updated.SortOrder));
        Assert.Equal(Plan.StarterCode, updated.Code);
        Assert.Equal(PlanAudience.Employer, updated.Audience);

        var log = await h.Fx.Db.AdminAuditLogs.AsNoTracking().SingleAsync();
        Assert.Equal(AuditActions.PlanUpdate, log.Action);
        Assert.Equal(AuditTargetTypes.Plan, log.TargetType);
        Assert.Contains("price 500000", log.Detail);
        Assert.Contains("price 650000", log.Detail);
    }

    [Theory]
    [InlineData(-1, 5, 30, "Price")]
    [InlineData(1000.5, 5, 30, "Price")]
    [InlineData(500000, 1001, 30, "quota")]
    [InlineData(500000, 5, 0, "duration")]
    [InlineData(500000, 5, 4000, "Duration")]
    public async Task UpdatePlan_RejectsInvalidValues(double price, int quota, int days, string expected)
    {
        await using var h = await CreateAsync();
        var starter = await PlanAsync(h.Fx, Plan.StarterCode);
        var request = RequestFrom(starter);
        request.Price = (decimal)price;
        request.JobQuota = quota;
        request.DurationDays = days;

        var result = await h.Service.UpdatePlanAsync(starter.Id, request);

        Assert.Equal(ServiceErrorType.Validation, result.ErrorType);
        Assert.Contains(result.Errors, error => error.Contains(expected, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(500_000m, (await PlanAsync(h.Fx, Plan.StarterCode)).Price);
        Assert.Empty(await h.Fx.Db.AdminAuditLogs.ToListAsync());
    }

    [Fact]
    public async Task UpdatePlan_FreePlanStaysFreeAndOnSale()
    {
        await using var h = await CreateAsync();
        var free = await PlanAsync(h.Fx, Plan.FreeCode);

        var priced = RequestFrom(free);
        priced.Price = 10_000;
        priced.DurationDays = 30;
        var deactivated = RequestFrom(free);
        deactivated.IsActive = false;
        var renamed = RequestFrom(free);
        renamed.JobQuota = 2;

        Assert.Equal(ServiceErrorType.Validation, (await h.Service.UpdatePlanAsync(free.Id, priced)).ErrorType);
        Assert.Equal(ServiceErrorType.Validation, (await h.Service.UpdatePlanAsync(free.Id, deactivated)).ErrorType);
        Assert.True((await h.Service.UpdatePlanAsync(free.Id, renamed)).Success);
        Assert.Equal(2, (await PlanAsync(h.Fx, Plan.FreeCode)).JobQuota);
        Assert.Equal(ServiceErrorType.NotFound, (await h.Service.UpdatePlanAsync(9999, renamed)).ErrorType);
    }

    [Fact]
    public async Task UpdatePlan_NewCheckoutsUseNewPrice_PendingPaymentsKeepTheirs()
    {
        await using var h = await CreateAsync();
        var fx = h.Fx;
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var owner = await MatchTestData.CreateEmployerAsync(fx, company.Id, "owner@acme.test");
        var vnPay = new VnPayService(Options.Create(new VnPayOptions
        {
            TmnCode = "TESTCODE",
            HashSecret = Secret,
            BaseUrl = "https://sandbox.vnpayment.vn/paymentv2/vpcpay.html",
            ReturnUrl = "https://localhost:5001/api/vnpay/return"
        }));
        var billing = new BillingService(fx.Db, vnPay, Options.Create(new BillingOptions()), h.Clock, NullLogger<BillingService>.Instance);

        var before = await billing.CreateEmployerPlanCheckoutAsync(owner.UserId, Plan.StarterCode, "127.0.0.1");
        var starter = await PlanAsync(fx, Plan.StarterCode);
        var request = RequestFrom(starter);
        request.Price = 650_000;
        Assert.True((await h.Service.UpdatePlanAsync(starter.Id, request)).Success);
        var after = await billing.CreateEmployerPlanCheckoutAsync(owner.UserId, Plan.StarterCode, "127.0.0.1");

        Assert.Equal(500_000m, before.Data!.Amount);
        Assert.Equal(650_000m, after.Data!.Amount);
        Assert.Equal(500_000m, (await fx.Db.Payments.AsNoTracking().SingleAsync(p => p.VnpTxnRef == before.Data.TxnRef)).Amount);

        request.IsActive = false;
        Assert.True((await h.Service.UpdatePlanAsync(starter.Id, request)).Success);
        var inactive = await billing.CreateEmployerPlanCheckoutAsync(owner.UserId, Plan.StarterCode, "127.0.0.1");
        Assert.Equal(ServiceErrorType.Validation, inactive.ErrorType);
    }

    [Fact]
    public async Task PremiumOffer_ReadsThePlanCatalogue()
    {
        await using var h = await CreateAsync();
        var premiumService = new CandidatePremiumService(h.Fx.Db, h.Clock);
        var plan = await PlanAsync(h.Fx, Plan.PremiumMonthlyCode);
        var request = RequestFrom(plan);
        request.Price = 120_000;
        request.DurationDays = 31;
        Assert.True((await h.Service.UpdatePlanAsync(plan.Id, request)).Success);

        var offer = await premiumService.GetOfferAsync();
        Assert.Equal((120_000m, 31), (offer!.Price, offer.DurationDays));

        request.IsActive = false;
        Assert.True((await h.Service.UpdatePlanAsync(plan.Id, request)).Success);
        Assert.Null(await premiumService.GetOfferAsync());
    }

    [Fact]
    public async Task ListPlans_EmployerFirst_WithPaidCounts()
    {
        await using var h = await CreateAsync();
        var plans = (await h.Service.ListPlansAsync()).Data!;

        Assert.Equal(
            [Plan.FreeCode, Plan.StarterCode, Plan.GrowthCode, Plan.PremiumMonthlyCode],
            plans.Select(plan => plan.Code).ToArray());
        Assert.All(plans, plan => Assert.Equal(0, plan.PaidPaymentCount));
    }

    // ------------------------------------------------------------------ A2.3 manual grants

    private static async Task AssertManualPaymentAsync(TestFixture fx, int paymentId, PaymentPurpose purpose, string adminId)
    {
        var payment = await fx.Db.Payments.AsNoTracking().SingleAsync(p => p.Id == paymentId);
        Assert.Equal(purpose, payment.Purpose);
        Assert.Equal(0m, payment.Amount);
        Assert.Equal(PaymentStatus.Paid, payment.Status);
        Assert.Equal(NowUtc, payment.PaidAt);
        Assert.Equal(adminId, payment.PayerUserId);
        Assert.StartsWith("MANUAL-", payment.VnpTxnRef);
        Assert.StartsWith(AdminBillingService.ManualGrantNotePrefix, payment.Note);
    }

    [Fact]
    public async Task GrantPlan_StacksLikeAPurchase_AndRecordsZeroPayment()
    {
        await using var h = await CreateAsync();
        var fx = h.Fx;
        var starter = await PlanAsync(fx, Plan.StarterCode);
        var growth = await PlanAsync(fx, Plan.GrowthCode);
        var company = await MatchTestData.CreateCompanyAsync(fx);
        company.PlanId = starter.Id;
        company.PlanStartedAt = NowUtc.AddDays(-20);
        company.PlanExpiresAt = NowUtc.AddDays(10);
        await fx.Db.SaveChangesAsync();
        fx.Db.ChangeTracker.Clear();

        var same = await h.Service.GrantCompanyPlanAsync(company.Id, Plan.StarterCode, "  Partner promotion ");

        Assert.True(same.Success, string.Join("; ", same.Errors));
        Assert.Equal(NowUtc.AddDays(40), same.Data!.ExpiresAt); // 10 days left + 30
        var reloaded = await fx.Db.CompanyProfiles.AsNoTracking().SingleAsync(c => c.Id == company.Id);
        Assert.Equal(NowUtc.AddDays(-20), reloaded.PlanStartedAt);
        await AssertManualPaymentAsync(fx, same.Data.PaymentId!.Value, PaymentPurpose.EmployerPlan, h.AdminId);

        fx.Db.ChangeTracker.Clear();
        var other = await h.Service.GrantCompanyPlanAsync(company.Id, Plan.GrowthCode, "Upgrade");
        reloaded = await fx.Db.CompanyProfiles.AsNoTracking().SingleAsync(c => c.Id == company.Id);
        Assert.Equal(growth.Id, reloaded.PlanId);
        Assert.Equal(NowUtc, reloaded.PlanStartedAt);
        Assert.Equal(NowUtc.AddDays(30), other.Data!.ExpiresAt);

        var logs = await fx.Db.AdminAuditLogs.AsNoTracking().OrderBy(l => l.Id).ToListAsync();
        Assert.Equal([AuditActions.BillingGrantPlan, AuditActions.BillingGrantPlan], logs.Select(l => l.Action).ToArray());
        Assert.All(logs, log => Assert.Equal((AuditTargetTypes.Company, company.Id.ToString()), (log.TargetType, log.TargetId)));
        Assert.Contains("Partner promotion", logs[0].Detail);
    }

    [Fact]
    public async Task GrantPlan_RejectsFreeCandidatePlansMissingReasonAndUnknownCompany()
    {
        await using var h = await CreateAsync();
        var company = await MatchTestData.CreateCompanyAsync(h.Fx);

        Assert.Equal(ServiceErrorType.Validation, (await h.Service.GrantCompanyPlanAsync(company.Id, Plan.FreeCode, "x")).ErrorType);
        Assert.Equal(ServiceErrorType.Validation, (await h.Service.GrantCompanyPlanAsync(company.Id, Plan.PremiumMonthlyCode, "x")).ErrorType);
        Assert.Equal(ServiceErrorType.Validation, (await h.Service.GrantCompanyPlanAsync(company.Id, Plan.StarterCode, " ")).ErrorType);
        Assert.Equal(ServiceErrorType.NotFound, (await h.Service.GrantCompanyPlanAsync(9999, Plan.StarterCode, "x")).ErrorType);
        Assert.Empty(await h.Fx.Db.Payments.ToListAsync());
        Assert.Empty(await h.Fx.Db.AdminAuditLogs.ToListAsync());
    }

    [Fact]
    public async Task Featured_GrantExtendsWindow_RevokeEndsItNow()
    {
        await using var h = await CreateAsync();
        var fx = h.Fx;
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var job = await MatchTestData.CreateJobAsync(fx, company.Id, []);
        job.FeaturedUntil = NowUtc.AddDays(2);
        await fx.Db.SaveChangesAsync();
        fx.Db.ChangeTracker.Clear();

        var granted = await h.Service.GrantFeaturedAsync(job.Id, 5, "Launch week");

        Assert.True(granted.Success, string.Join("; ", granted.Errors));
        Assert.Equal(NowUtc.AddDays(7), granted.Data!.ExpiresAt);
        await AssertManualPaymentAsync(fx, granted.Data.PaymentId!.Value, PaymentPurpose.EmployerFeatured, h.AdminId);

        fx.Db.ChangeTracker.Clear();
        var revoked = await h.Service.RevokeFeaturedAsync(job.Id, "Complaint");
        Assert.True(revoked.Success, string.Join("; ", revoked.Errors));
        Assert.Equal(NowUtc, (await fx.Db.JobPostings.AsNoTracking().SingleAsync(j => j.Id == job.Id)).FeaturedUntil);

        fx.Db.ChangeTracker.Clear();
        Assert.Equal(ServiceErrorType.Conflict, (await h.Service.RevokeFeaturedAsync(job.Id, "Again")).ErrorType);
        Assert.Equal(
            [AuditActions.BillingGrantFeatured, AuditActions.BillingRevokeFeatured],
            await fx.Db.AdminAuditLogs.AsNoTracking().OrderBy(l => l.Id).Select(l => l.Action).ToArrayAsync());
    }

    [Fact]
    public async Task Featured_RefusesInactiveOrRemovedJobsAndBadDays()
    {
        await using var h = await CreateAsync();
        var company = await MatchTestData.CreateCompanyAsync(h.Fx);
        var closed = await MatchTestData.CreateJobAsync(h.Fx, company.Id, [], status: JobStatus.Closed);
        var removed = await MatchTestData.CreateJobAsync(h.Fx, company.Id, []);
        removed.ModeratedAt = NowUtc;
        var open = await MatchTestData.CreateJobAsync(h.Fx, company.Id, []);
        await h.Fx.Db.SaveChangesAsync();

        Assert.Equal(ServiceErrorType.Conflict, (await h.Service.GrantFeaturedAsync(closed.Id, 7, "x")).ErrorType);
        Assert.Equal(ServiceErrorType.Conflict, (await h.Service.GrantFeaturedAsync(removed.Id, 7, "x")).ErrorType);
        Assert.Equal(ServiceErrorType.Validation, (await h.Service.GrantFeaturedAsync(open.Id, 0, "x")).ErrorType);
        Assert.Equal(ServiceErrorType.Validation, (await h.Service.GrantFeaturedAsync(open.Id, 366, "x")).ErrorType);
        Assert.Equal(ServiceErrorType.NotFound, (await h.Service.GrantFeaturedAsync(9999, 7, "x")).ErrorType);
        Assert.Empty(await h.Fx.Db.Payments.ToListAsync());
    }

    [Fact]
    public async Task Featured_RefusesDraftModeratedExpiredPendingAndSuspendedCompanyJobs()
    {
        await using var h = await CreateAsync();
        var company = await MatchTestData.CreateCompanyAsync(h.Fx);
        var draft = await MatchTestData.CreateJobAsync(h.Fx, company.Id, [], status: JobStatus.Draft);
        var moderated = await MatchTestData.CreateJobAsync(h.Fx, company.Id, []);
        moderated.ModeratedAt = NowUtc;
        var expired = await MatchTestData.CreateJobAsync(h.Fx, company.Id, []);
        expired.ExpiryDate = NowUtc.AddDays(-1);
        var pendingCompany = await MatchTestData.CreateCompanyAsync(h.Fx);
        pendingCompany.Status = CompanyStatus.Pending;
        var pendingJob = await MatchTestData.CreateJobAsync(h.Fx, pendingCompany.Id, []);
        var suspendedCompany = await MatchTestData.CreateCompanyAsync(h.Fx);
        suspendedCompany.IsActive = false;
        var suspendedJob = await MatchTestData.CreateJobAsync(h.Fx, suspendedCompany.Id, []);
        await h.Fx.Db.SaveChangesAsync();
        h.Fx.Db.ChangeTracker.Clear();

        Assert.Equal(ServiceErrorType.Conflict, (await h.Service.GrantFeaturedAsync(draft.Id, 7, "x")).ErrorType);
        Assert.Equal(ServiceErrorType.Conflict, (await h.Service.GrantFeaturedAsync(moderated.Id, 7, "x")).ErrorType);
        Assert.Equal(ServiceErrorType.Conflict, (await h.Service.GrantFeaturedAsync(expired.Id, 7, "x")).ErrorType);
        Assert.Equal(ServiceErrorType.Conflict, (await h.Service.GrantFeaturedAsync(pendingJob.Id, 7, "x")).ErrorType);
        Assert.Equal(ServiceErrorType.Conflict, (await h.Service.GrantFeaturedAsync(suspendedJob.Id, 7, "x")).ErrorType);
        Assert.Empty(await h.Fx.Db.Payments.ToListAsync());
    }

    [Fact]
    public async Task GrantPremium_StacksAndTargetsTheUser()
    {
        await using var h = await CreateAsync();
        var fx = h.Fx;
        var (candidate, _) = await MatchTestData.CreateCandidateAsync(fx, "cand@example.com");
        candidate.PremiumUntil = NowUtc.AddDays(5);
        candidate.PremiumStartedAt = NowUtc.AddDays(-25);
        await fx.Db.SaveChangesAsync();
        fx.Db.ChangeTracker.Clear();

        var result = await h.Service.GrantCandidatePremiumAsync(candidate.UserId, Plan.PremiumMonthlyCode, "Contest winner");

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal(NowUtc.AddDays(35), result.Data!.ExpiresAt);
        var reloaded = await fx.Db.Candidates.AsNoTracking().SingleAsync(c => c.Id == candidate.Id);
        Assert.Equal(reloaded.PremiumUntil, reloaded.BoostUntil);
        Assert.Equal(NowUtc.AddDays(-25), reloaded.PremiumStartedAt);
        await AssertManualPaymentAsync(fx, result.Data.PaymentId!.Value, PaymentPurpose.CandidatePremium, h.AdminId);
        var log = await fx.Db.AdminAuditLogs.AsNoTracking().SingleAsync();
        Assert.Equal((AuditActions.BillingGrantPremium, AuditTargetTypes.User, candidate.UserId), (log.Action, log.TargetType, log.TargetId));
    }

    [Fact]
    public async Task GrantPremium_RejectsNonCandidatesAndEmployerPlans()
    {
        await using var h = await CreateAsync();
        var (candidate, _) = await MatchTestData.CreateCandidateAsync(h.Fx, "cand@example.com");

        Assert.Equal(ServiceErrorType.NotFound, (await h.Service.GrantCandidatePremiumAsync(h.AdminId, Plan.PremiumMonthlyCode, "x")).ErrorType);
        Assert.Equal(ServiceErrorType.Validation, (await h.Service.GrantCandidatePremiumAsync(candidate.UserId, Plan.StarterCode, "x")).ErrorType);
    }

    [Fact]
    public async Task Grants_WithoutSignedInAdmin_Throw_AndChangeNothing()
    {
        await using var h = await CreateAsync();
        var company = await MatchTestData.CreateCompanyAsync(h.Fx);
        h.Fx.AuthStateProvider.SignIn(new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity()));

        await Assert.ThrowsAsync<InvalidOperationException>(() => h.Service.GrantCompanyPlanAsync(company.Id, Plan.StarterCode, "x"));

        Assert.Empty(await h.Fx.Db.Payments.ToListAsync());
        Assert.Null((await h.Fx.Db.CompanyProfiles.AsNoTracking().SingleAsync(c => c.Id == company.Id)).PlanExpiresAt);
    }

    [Fact]
    public async Task ManualGrants_AppearInPayments_ButNotInRevenueOrPaidCounts()
    {
        await using var h = await CreateAsync();
        var company = await MatchTestData.CreateCompanyAsync(h.Fx);
        Assert.True((await h.Service.GrantCompanyPlanAsync(company.Id, Plan.StarterCode, "Promo")).Success);

        var listed = Assert.Single((await h.Service.ListPaymentsAsync(new AdminPaymentQuery())).Data!.Items);
        Assert.True(listed.IsManualGrant);
        Assert.Equal(0, (await h.Service.ListPlansAsync()).Data!.Single(p => p.Code == Plan.StarterCode).PaidPaymentCount);

        var report = (await new AdminReportService(h.Fx.Db, h.Clock).GetReportAsync(1)).Data!;
        Assert.Equal(0m, report.TotalRevenue);
        Assert.Equal(0, report.Months.Single().PaidPayments);

        var dashboard = (await new AdminService(h.Fx.Db, h.Fx.UserManager, h.Fx.RoleManager, h.Fx.CreateAuditService(), h.Clock).GetDashboardAsync()).Data!;
        Assert.Equal(0, dashboard.PaidPaymentsThisMonth);
    }

    [Fact]
    public async Task GrantCompanyPlan_RejectsSuspendedCompanyAndZeroDurationPlan()
    {
        await using var h = await CreateAsync();
        var company = await MatchTestData.CreateCompanyAsync(h.Fx);
        company.IsActive = false;
        var starter = await PlanAsync(h.Fx, Plan.StarterCode);
        var trackedStarter = await h.Fx.Db.Plans.SingleAsync(p => p.Id == starter.Id);
        trackedStarter.DurationDays = 0;
        await h.Fx.Db.SaveChangesAsync();

        var result = await h.Service.GrantCompanyPlanAsync(company.Id, Plan.StarterCode, "Promo");

        Assert.False(result.Success);
        var reloaded = await h.Fx.Db.CompanyProfiles.AsNoTracking().SingleAsync(c => c.Id == company.Id);
        Assert.Null(reloaded.PlanId);
        Assert.Null(reloaded.PlanExpiresAt);
        Assert.Empty(await h.Fx.Db.Payments.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task GrantCandidatePremium_RejectsInactivePlan()
    {
        await using var h = await CreateAsync();
        var (candidate, _) = await MatchTestData.CreateCandidateAsync(h.Fx, "inactive-plan@example.com");
        var premium = await h.Fx.Db.Plans.SingleAsync(p => p.Code == Plan.PremiumMonthlyCode);
        premium.IsActive = false;
        await h.Fx.Db.SaveChangesAsync();

        var result = await h.Service.GrantCandidatePremiumAsync(
            candidate.UserId, Plan.PremiumMonthlyCode, "Promo");

        Assert.False(result.Success);
        Assert.Null((await h.Fx.Db.Candidates.AsNoTracking()
            .SingleAsync(c => c.Id == candidate.Id)).PremiumUntil);
        Assert.Empty(await h.Fx.Db.Payments.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task ManualGrants_SameIdempotencyKey_DoNotStack()
    {
        await using var h = await CreateAsync();
        var fx = h.Fx;
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var job = await MatchTestData.CreateJobAsync(fx, company.Id, []);
        var (candidate, _) = await MatchTestData.CreateCandidateAsync(fx, "cand@example.com");

        var planFirst = await h.Service.GrantCompanyPlanAsync(company.Id, Plan.StarterCode, "Promo", idempotencyKey: "grant-plan-1");
        var planRetry = await h.Service.GrantCompanyPlanAsync(company.Id, Plan.StarterCode, "Promo", idempotencyKey: "grant-plan-1");
        Assert.True(planFirst.Success, string.Join("; ", planFirst.Errors));
        Assert.Equal(planFirst.Data!.PaymentId, planRetry.Data!.PaymentId);
        Assert.Equal(NowUtc.AddDays(30), planRetry.Data.ExpiresAt);
        Assert.Equal(1, await fx.Db.Payments.CountAsync(p => p.Purpose == PaymentPurpose.EmployerPlan));

        var premiumFirst = await h.Service.GrantCandidatePremiumAsync(candidate.UserId, Plan.PremiumMonthlyCode, "Prize", idempotencyKey: "grant-premium-1");
        var premiumRetry = await h.Service.GrantCandidatePremiumAsync(candidate.UserId, Plan.PremiumMonthlyCode, "Prize", idempotencyKey: "grant-premium-1");
        Assert.True(premiumFirst.Success, string.Join("; ", premiumFirst.Errors));
        Assert.Equal(premiumFirst.Data!.PaymentId, premiumRetry.Data!.PaymentId);
        Assert.Equal(NowUtc.AddDays(30), premiumRetry.Data.ExpiresAt);
        Assert.Equal(1, await fx.Db.Payments.CountAsync(p => p.Purpose == PaymentPurpose.CandidatePremium));

        var featuredFirst = await h.Service.GrantFeaturedAsync(job.Id, 5, "Launch", idempotencyKey: "grant-featured-1");
        var featuredRetry = await h.Service.GrantFeaturedAsync(job.Id, 5, "Launch", idempotencyKey: "grant-featured-1");
        Assert.True(featuredFirst.Success, string.Join("; ", featuredFirst.Errors));
        Assert.Equal(featuredFirst.Data!.PaymentId, featuredRetry.Data!.PaymentId);
        Assert.Equal(NowUtc.AddDays(5), featuredRetry.Data.ExpiresAt);
        Assert.Equal(1, await fx.Db.Payments.CountAsync(p => p.Purpose == PaymentPurpose.EmployerFeatured));

        var featuredOtherDays = await h.Service.GrantFeaturedAsync(job.Id, 7, "Launch", idempotencyKey: "grant-featured-1");
        Assert.Equal(ServiceErrorType.Conflict, featuredOtherDays.ErrorType);
        Assert.Equal(1, await fx.Db.Payments.CountAsync(p => p.Purpose == PaymentPurpose.EmployerFeatured));

        var payments = await fx.Db.Payments.AsNoTracking().OrderBy(p => p.Id).ToListAsync();
        Assert.Equal(["grant-plan-1", "grant-premium-1", "grant-featured-1"],
            payments.Select(p => p.ManualGrantIdempotencyKey!).ToArray());
    }

    [Fact]
    public async Task RevokeCompanyPlan_ShortensByStoredDuration_ThenClearsAndMarksRevoked()
    {
        await using var h = await CreateAsync();
        var fx = h.Fx;
        var starter = await PlanAsync(fx, Plan.StarterCode);
        var company = await MatchTestData.CreateCompanyAsync(fx);
        company.PlanId = starter.Id;
        company.PlanStartedAt = NowUtc.AddDays(-20);
        company.PlanExpiresAt = NowUtc.AddDays(10);
        await fx.Db.SaveChangesAsync();
        fx.Db.ChangeTracker.Clear();

        var granted = await h.Service.GrantCompanyPlanAsync(company.Id, Plan.StarterCode, "Promo");
        Assert.True(granted.Success, string.Join("; ", granted.Errors));
        Assert.Equal(NowUtc.AddDays(40), granted.Data!.ExpiresAt);
        fx.Db.ChangeTracker.Clear();

        var revoked = await h.Service.RevokeCompanyPlanAsync(company.Id, "Granted by mistake");
        Assert.True(revoked.Success, string.Join("; ", revoked.Errors));
        Assert.Equal(NowUtc.AddDays(10), revoked.Data!.ExpiresAt);
        Assert.Equal(NowUtc.AddDays(10),
            (await fx.Db.CompanyProfiles.AsNoTracking().SingleAsync(c => c.Id == company.Id)).PlanExpiresAt);
        Assert.Equal(PaymentStatus.Revoked,
            (await fx.Db.Payments.AsNoTracking().SingleAsync(p => p.Id == granted.Data.PaymentId)).Status);
        Assert.Equal(ServiceErrorType.Conflict, (await h.Service.RevokeCompanyPlanAsync(company.Id, "Again")).ErrorType);

        fx.Db.ChangeTracker.Clear();
        var growthGrant = await h.Service.GrantCompanyPlanAsync(company.Id, Plan.GrowthCode, "Upgrade");
        Assert.True(growthGrant.Success, string.Join("; ", growthGrant.Errors));
        Assert.Equal(NowUtc.AddDays(30), growthGrant.Data!.ExpiresAt);
        fx.Db.ChangeTracker.Clear();

        var cleared = await h.Service.RevokeCompanyPlanAsync(company.Id, "Take it back");
        Assert.True(cleared.Success, string.Join("; ", cleared.Errors));
        Assert.Equal(NowUtc, cleared.Data!.ExpiresAt);
        Assert.Equal(NowUtc,
            (await fx.Db.CompanyProfiles.AsNoTracking().SingleAsync(c => c.Id == company.Id)).PlanExpiresAt);

        Assert.Equal(
            [AuditActions.BillingGrantPlan, AuditActions.BillingRevokePlan, AuditActions.BillingGrantPlan, AuditActions.BillingRevokePlan],
            await fx.Db.AdminAuditLogs.AsNoTracking().OrderBy(l => l.Id).Select(l => l.Action).ToArrayAsync());
    }

    [Fact]
    public async Task RevokeCandidatePremium_ShortensByStoredDurationAndMarksRevoked()
    {
        await using var h = await CreateAsync();
        var fx = h.Fx;
        var (candidate, _) = await MatchTestData.CreateCandidateAsync(fx, "cand@example.com");
        candidate.PremiumUntil = NowUtc.AddDays(5);
        candidate.PremiumStartedAt = NowUtc.AddDays(-25);
        await fx.Db.SaveChangesAsync();
        fx.Db.ChangeTracker.Clear();

        var granted = await h.Service.GrantCandidatePremiumAsync(candidate.UserId, Plan.PremiumMonthlyCode, "Prize");
        Assert.True(granted.Success, string.Join("; ", granted.Errors));
        Assert.Equal(NowUtc.AddDays(35), granted.Data!.ExpiresAt);
        fx.Db.ChangeTracker.Clear();

        var revoked = await h.Service.RevokeCandidatePremiumAsync(candidate.UserId, "Granted by mistake");
        Assert.True(revoked.Success, string.Join("; ", revoked.Errors));
        Assert.Equal(NowUtc.AddDays(5), revoked.Data!.ExpiresAt);

        var reloaded = await fx.Db.Candidates.AsNoTracking().SingleAsync(c => c.Id == candidate.Id);
        Assert.Equal(NowUtc.AddDays(5), reloaded.PremiumUntil);
        Assert.Equal(NowUtc.AddDays(5), reloaded.BoostUntil);
        Assert.Equal(PaymentStatus.Revoked,
            (await fx.Db.Payments.AsNoTracking().SingleAsync(p => p.Id == granted.Data.PaymentId)).Status);
        Assert.Equal(ServiceErrorType.Conflict, (await h.Service.RevokeCandidatePremiumAsync(candidate.UserId, "Again")).ErrorType);

        var log = await fx.Db.AdminAuditLogs.AsNoTracking().OrderBy(l => l.Id).Select(l => l.Action).ToArrayAsync();
        Assert.Equal([AuditActions.BillingGrantPremium, AuditActions.BillingRevokePremium], log);
    }

    [Fact]
    public async Task ManualGrant_StaleConcurrentRetryWithSameKey_ReturnsWinnerNotConflict()
    {
        await using var h = await CreateAsync();
        var fx = h.Fx;
        var company = await MatchTestData.CreateCompanyAsync(fx);

        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(h.Fx.Connection).Options;
        await using var secondContext = new ApplicationDbContext(options);
        _ = await secondContext.CompanyProfiles.SingleAsync(c => c.Id == company.Id);
        var secondService = new AdminBillingService(
            secondContext,
            new AdminAuditService(secondContext, h.Fx.HttpContextAccessor, h.Fx.AuthStateProvider),
            Options.Create(new BillingOptions { FeaturedDays = 7 }),
            new VnPayService(Options.Create(new VnPayOptions())),
            NullLogger<AdminBillingService>.Instance,
            h.Clock);

        var first = await h.Service.GrantCompanyPlanAsync(company.Id, Plan.StarterCode, "Promo", idempotencyKey: "race-key-1");
        Assert.True(first.Success, string.Join("; ", first.Errors));

        var retry = await secondService.GrantCompanyPlanAsync(company.Id, Plan.StarterCode, "Promo", idempotencyKey: "race-key-1");

        Assert.True(retry.Success, string.Join("; ", retry.Errors));
        Assert.Equal(first.Data!.PaymentId, retry.Data!.PaymentId);
        Assert.Single(await fx.Db.Payments.AsNoTracking().ToListAsync());
        Assert.Equal(NowUtc.AddDays(30),
            (await fx.Db.CompanyProfiles.AsNoTracking().SingleAsync(c => c.Id == company.Id)).PlanExpiresAt);
    }

    [Fact]
    public async Task ManualGrant_IdempotencyKeyReusedForDifferentTargetOrPurpose_Conflicts()
    {
        await using var h = await CreateAsync();
        var fx = h.Fx;
        var companyA = await MatchTestData.CreateCompanyAsync(fx);
        var companyB = await MatchTestData.CreateCompanyAsync(fx);
        var job = await MatchTestData.CreateJobAsync(fx, companyA.Id, []);
        var (candidate, _) = await MatchTestData.CreateCandidateAsync(fx, "cand@example.com");

        var granted = await h.Service.GrantCompanyPlanAsync(companyA.Id, Plan.StarterCode, "Promo", idempotencyKey: "shared-key");
        Assert.True(granted.Success, string.Join("; ", granted.Errors));

        Assert.Equal(ServiceErrorType.Conflict,
            (await h.Service.GrantCompanyPlanAsync(companyB.Id, Plan.StarterCode, "Promo", idempotencyKey: "shared-key")).ErrorType);
        Assert.Null((await fx.Db.CompanyProfiles.AsNoTracking().SingleAsync(c => c.Id == companyB.Id)).PlanId);

        Assert.Equal(ServiceErrorType.Conflict,
            (await h.Service.GrantCompanyPlanAsync(companyA.Id, Plan.GrowthCode, "Promo", idempotencyKey: "shared-key")).ErrorType);
        Assert.Equal(NowUtc.AddDays(30),
            (await fx.Db.CompanyProfiles.AsNoTracking().SingleAsync(c => c.Id == companyA.Id)).PlanExpiresAt);

        Assert.Equal(ServiceErrorType.Conflict,
            (await h.Service.GrantFeaturedAsync(job.Id, 5, "Launch", idempotencyKey: "shared-key")).ErrorType);
        Assert.Equal(ServiceErrorType.Conflict,
            (await h.Service.GrantCandidatePremiumAsync(candidate.UserId, Plan.PremiumMonthlyCode, "Prize", idempotencyKey: "shared-key")).ErrorType);

        Assert.Single(await fx.Db.Payments.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task RevokeCompanyPlan_ManualGrantFromLapsedPeriod_Conflicts()
    {
        await using var h = await CreateAsync();
        var fx = h.Fx;
        var company = await MatchTestData.CreateCompanyAsync(fx);

        var granted = await h.Service.GrantCompanyPlanAsync(company.Id, Plan.StarterCode, "Promo");
        Assert.True(granted.Success, string.Join("; ", granted.Errors));

        // Simulate a later purchase starting a new period after the manual period lapsed.
        var row = await fx.Db.CompanyProfiles.SingleAsync(c => c.Id == company.Id);
        row.PlanStartedAt = NowUtc.AddDays(40);
        row.PlanExpiresAt = NowUtc.AddDays(70);
        await fx.Db.SaveChangesAsync();
        fx.Db.ChangeTracker.Clear();

        var revoked = await h.Service.RevokeCompanyPlanAsync(company.Id, "Too late");

        Assert.Equal(ServiceErrorType.Conflict, revoked.ErrorType);
        Assert.Equal(NowUtc.AddDays(70),
            (await fx.Db.CompanyProfiles.AsNoTracking().SingleAsync(c => c.Id == company.Id)).PlanExpiresAt);
        Assert.Equal(PaymentStatus.Paid,
            (await fx.Db.Payments.AsNoTracking().SingleAsync(p => p.Id == granted.Data!.PaymentId)).Status);
    }

    [Fact]
    public async Task RevokeCandidatePremium_ManualGrantFromLapsedPeriod_Conflicts()
    {
        await using var h = await CreateAsync();
        var fx = h.Fx;
        var (candidate, _) = await MatchTestData.CreateCandidateAsync(fx, "cand@example.com");

        var granted = await h.Service.GrantCandidatePremiumAsync(candidate.UserId, Plan.PremiumMonthlyCode, "Prize");
        Assert.True(granted.Success, string.Join("; ", granted.Errors));

        var row = await fx.Db.Candidates.SingleAsync(c => c.Id == candidate.Id);
        row.PremiumStartedAt = NowUtc.AddDays(40);
        row.PremiumUntil = NowUtc.AddDays(70);
        row.BoostUntil = NowUtc.AddDays(70);
        await fx.Db.SaveChangesAsync();
        fx.Db.ChangeTracker.Clear();

        var revoked = await h.Service.RevokeCandidatePremiumAsync(candidate.UserId, "Too late");

        Assert.Equal(ServiceErrorType.Conflict, revoked.ErrorType);
        Assert.Equal(NowUtc.AddDays(70),
            (await fx.Db.Candidates.AsNoTracking().SingleAsync(c => c.Id == candidate.Id)).PremiumUntil);
        Assert.Equal(PaymentStatus.Paid,
            (await fx.Db.Payments.AsNoTracking().SingleAsync(p => p.Id == granted.Data!.PaymentId)).Status);
    }

    // Rendezvous both parallel grant attempts right after their idempotency pre-check queries,
    // so the overlap is forced instead of depending on thread scheduling.
    private sealed class PreCheckBarrierInterceptor(System.Threading.Barrier barrier)
        : DbCommandInterceptor
    {
        private int _arrivals;

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("ManualGrantIdempotencyKey", StringComparison.Ordinal)
                && command.CommandText.Contains("SELECT", StringComparison.OrdinalIgnoreCase)
                && System.Threading.Interlocked.Increment(ref _arrivals) <= 2)
            {
                await Task.Run(() => barrier.SignalAndWait(TimeSpan.FromSeconds(30))); 
            }

            return result;
        }
    }

    [Fact]
    public async Task ManualGrant_TrueParallelSameKey_BothReturnWinnerOnce()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"hj-grant-{Guid.NewGuid():N}.db");
        var connectionString = $"Data Source={dbPath};Default Timeout=30";
        TestFixture? fx = null;
        try
        {
            fx = await TestFixture.CreateAsync(sqliteConnectionString: connectionString);
            await DatabaseSeeder.SeedAsync(fx.Db, NullLogger.Instance);
            var admin = await fx.SeedUserAsync(AdminEmail, role: AppRoles.Admin);
            fx.SignInAdminOnCircuit(admin.Id, AdminEmail);
            var company = await MatchTestData.CreateCompanyAsync(fx);
            fx.Db.ChangeTracker.Clear();

            var clock = new FakeTimeProvider(Now);
            var barrier = new System.Threading.Barrier(2);
            var interceptor = new PreCheckBarrierInterceptor(barrier);
            var options1 = new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseSqlite(connectionString).AddInterceptors(interceptor).Options;
            await using var firstContext = new ApplicationDbContext(options1);
            var service1 = new AdminBillingService(
                firstContext,
                new AdminAuditService(firstContext, fx.HttpContextAccessor, fx.AuthStateProvider),
                Options.Create(new BillingOptions { FeaturedDays = 7 }),
                new VnPayService(Options.Create(new VnPayOptions())),
                NullLogger<AdminBillingService>.Instance,
                clock);
            var options2 = new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseSqlite(connectionString).AddInterceptors(interceptor).Options;
            await using var secondContext = new ApplicationDbContext(options2);
            var service2 = new AdminBillingService(
                secondContext,
                new AdminAuditService(secondContext, fx.HttpContextAccessor, fx.AuthStateProvider),
                Options.Create(new BillingOptions { FeaturedDays = 7 }),
                new VnPayService(Options.Create(new VnPayOptions())),
                NullLogger<AdminBillingService>.Instance,
                clock);

            var results = await Task.WhenAll(
                service1.GrantCompanyPlanAsync(company.Id, Plan.StarterCode, "Promo", idempotencyKey: "parallel-key-1"),
                service2.GrantCompanyPlanAsync(company.Id, Plan.StarterCode, "Promo", idempotencyKey: "parallel-key-1"));

            Assert.All(results, result => Assert.True(result.Success, string.Join("; ", result.Errors)));
            Assert.Equal(results[0].Data!.PaymentId, results[1].Data!.PaymentId);
            Assert.Single(await fx.Db.Payments.AsNoTracking().ToListAsync());
            Assert.Equal(NowUtc.AddDays(30),
                (await fx.Db.CompanyProfiles.AsNoTracking().SingleAsync(c => c.Id == company.Id)).PlanExpiresAt);
        }
        finally
        {
            if (fx is not null)
            {
                Microsoft.Data.Sqlite.SqliteConnection.ClearPool(fx.Connection);
                await fx.DisposeAsync();
            }

            try
            {
                foreach (var suffix in new[] { "", "-wal", "-shm" })
                {
                    var file = dbPath + suffix;
                    if (File.Exists(file))
                    {
                        File.Delete(file);
                    }
                }
            }
            catch (IOException)
            {
                // Pooled connections can linger briefly; a leftover temp file is harmless.
            }
        }
    }

    [Fact]
    public async Task ConcurrentManualGrants_StaleSecondReturnsConflictAndPersistsOnce()
    {
        await using var h = await CreateAsync();
        var company = await MatchTestData.CreateCompanyAsync(h.Fx);

        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(h.Fx.Connection).Options;
        await using var secondContext = new ApplicationDbContext(options);
        _ = await secondContext.CompanyProfiles.SingleAsync(c => c.Id == company.Id);
        var secondService = new AdminBillingService(
            secondContext,
            new AdminAuditService(secondContext, h.Fx.HttpContextAccessor, h.Fx.AuthStateProvider),
            Options.Create(new BillingOptions { FeaturedDays = 7 }),
            new VnPayService(Options.Create(new VnPayOptions())),
            NullLogger<AdminBillingService>.Instance,
            h.Clock);

        Assert.True((await h.Service.GrantCompanyPlanAsync(company.Id, Plan.StarterCode, "First")).Success);
        var second = await secondService.GrantCompanyPlanAsync(company.Id, Plan.StarterCode, "Second");

        Assert.Equal(ServiceErrorType.Conflict, second.ErrorType);
        Assert.Single(await h.Fx.Db.Payments.AsNoTracking().ToListAsync());
        var starter = await PlanAsync(h.Fx, Plan.StarterCode);
        Assert.Equal(NowUtc.AddDays(starter.DurationDays),
            (await h.Fx.Db.CompanyProfiles.AsNoTracking().SingleAsync(c => c.Id == company.Id)).PlanExpiresAt);
    }

    [Fact]
    public async Task UnrelatedCompanyEdit_AfterConcurrentGrant_StillSaves()
    {
        await using var h = await CreateAsync();
        var company = await MatchTestData.CreateCompanyAsync(h.Fx);

        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(h.Fx.Connection).Options;
        await using var secondContext = new ApplicationDbContext(options);
        var staleCompany = await secondContext.CompanyProfiles.SingleAsync(c => c.Id == company.Id);

        Assert.True((await h.Service.GrantCompanyPlanAsync(company.Id, Plan.StarterCode, "First")).Success);

        staleCompany.CompanyName = "Renamed Co";
        await secondContext.SaveChangesAsync();

        var reloaded = await h.Fx.Db.CompanyProfiles.AsNoTracking().SingleAsync(c => c.Id == company.Id);
        var starter = await PlanAsync(h.Fx, Plan.StarterCode);
        Assert.Equal("Renamed Co", reloaded.CompanyName);
        Assert.Equal(NowUtc.AddDays(starter.DurationDays), reloaded.PlanExpiresAt);
    }
}
