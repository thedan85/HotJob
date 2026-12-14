using hotjob.Data;
using hotjob.Models.Billing;
using hotjob.Models.Job;
using hotjob.Models.Users;
using hotjob.Services.Billing;
using hotjob.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using hotjob.Controllers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace hotjob.Tests.BillingTests;

/// <summary>Checkout creation, callback verification and entitlement grants (contract D4–D6).</summary>
public sealed class BillingServiceTests
{
    private const string Secret = "test-hash-secret";
    private static readonly DateTimeOffset Start = new(2026, 10, 27, 8, 0, 0, TimeSpan.Zero);

    private sealed record Harness(
        TestFixture Fixture,
        FakeTimeProvider Clock,
        VnPayService VnPay,
        BillingService Billing,
        string UserId,
        CompanyProfile Company) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Fixture.DisposeAsync();
    }

    private static VnPayService NewVnPay(bool configured = true) => new(Options.Create(new VnPayOptions
    {
        TmnCode = configured ? "TESTCODE" : string.Empty,
        HashSecret = configured ? Secret : string.Empty,
        BaseUrl = "https://sandbox.vnpayment.vn/paymentv2/vpcpay.html",
        ReturnUrl = "https://localhost:5001/api/vnpay/return"
    }));

    private static BillingService NewBilling(
        TestFixture fx,
        FakeTimeProvider clock,
        VnPayService vnPay) => new(
        fx.Db,
        vnPay,
        Options.Create(new BillingOptions { FeaturedPrice = 200_000, FeaturedDays = 7 }),
        clock,
        NullLogger<BillingService>.Instance);

    private static async Task<Harness> CreateHarnessAsync(bool configured = true, bool owner = true)
    {
        var fx = await TestFixture.CreateAsync();
        await DatabaseSeeder.SeedAsync(fx.Db, NullLogger.Instance);

        var user = await fx.SeedUserAsync("owner@example.com", "Str0ng!Pass1", AppRoles.Employer);
        var company = new CompanyProfile
        {
            CompanyName = $"Co {Guid.NewGuid():N}",
            Status = CompanyStatus.Approved
        };
        fx.Db.CompanyProfiles.Add(company);
        await fx.Db.SaveChangesAsync();
        fx.Db.Employers.Add(new Employer
        {
            UserId = user.Id,
            CompanyProfileId = company.Id,
            FullName = "Owner",
            IsOwner = owner,
            MembershipStatus = MembershipStatus.Active
        });
        await fx.Db.SaveChangesAsync();

        var clock = new FakeTimeProvider(Start);
        var vnPay = NewVnPay(configured);
        return new Harness(fx, clock, vnPay, NewBilling(fx, clock, vnPay), user.Id, company);
    }

    private static async Task<Payment> PaymentAsync(Harness h, string txnRef) =>
        await h.Fixture.Db.Payments.AsNoTracking().SingleAsync(p => p.VnpTxnRef == txnRef);

    private static Dictionary<string, string?> Callback(
        string txnRef,
        long amountInCents,
        string responseCode = "00",
        string transactionStatus = "00",
        string? currCode = "VND",
        string tmnCode = "TESTCODE")
    {
        var query = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["vnp_TxnRef"] = txnRef,
            ["vnp_Amount"] = amountInCents.ToString(),
            ["vnp_ResponseCode"] = responseCode,
            ["vnp_TransactionStatus"] = transactionStatus,
            ["vnp_TransactionNo"] = "14000001",
            ["vnp_BankCode"] = "NCB",
            ["vnp_PayDate"] = "20261027150000",
            ["vnp_CurrCode"] = currCode,
            ["vnp_TmnCode"] = tmnCode
        };
        query["vnp_SecureHash"] = VnPayService.ComputeHash(VnPayService.BuildSignedPayload(query), Secret);
        return query;
    }

    [Fact]
    public async Task EmployerCheckout_CreatesPendingPaymentWithServerPrice()
    {
        await using var h = await CreateHarnessAsync();

        var result = await h.Billing.CreateEmployerPlanCheckoutAsync(h.UserId, Plan.StarterCode, "203.0.113.7");

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.NotNull(result.Data);
        Assert.Equal(500_000, result.Data!.Amount);
        Assert.Equal("EmployerPlan", result.Data.Purpose);
        Assert.Contains("vnp_Amount=50000000", result.Data.PaymentUrl);

        var payment = await PaymentAsync(h, result.Data.TxnRef);
        Assert.Equal(PaymentStatus.Pending, payment.Status);
        Assert.Equal(500_000, payment.Amount);
        Assert.Equal(h.Company.Id, payment.CompanyProfileId);
    }

    [Fact]
    public async Task ValidCallback_PaysPaymentAndActivatesPlan()
    {
        await using var h = await CreateHarnessAsync();
        var checkout = await h.Billing.CreateEmployerPlanCheckoutAsync(h.UserId, Plan.StarterCode, "127.0.0.1");

        var result = await h.Billing.ProcessCallbackAsync(
            Callback(checkout.Data!.TxnRef, 50_000_000));

        Assert.Equal("00", result.RspCode);
        Assert.True(result.Granted);

        var payment = await PaymentAsync(h, checkout.Data.TxnRef);
        Assert.Equal(PaymentStatus.Paid, payment.Status);
        Assert.NotNull(payment.PaidAt);

        var company = await h.Fixture.Db.CompanyProfiles.AsNoTracking().SingleAsync(c => c.Id == h.Company.Id);
        var plan = await h.Fixture.Db.Plans.AsNoTracking().SingleAsync(p => p.Code == Plan.StarterCode);
        Assert.Equal(plan.Id, company.PlanId);
        Assert.Equal(Start.UtcDateTime, company.PlanStartedAt);
        Assert.Equal(Start.UtcDateTime.AddDays(30), company.PlanExpiresAt);
    }

    [Fact]
    public async Task ReplayedCallback_IsIdempotentAndDoesNotExtendAgain()
    {
        await using var h = await CreateHarnessAsync();
        var checkout = await h.Billing.CreateEmployerPlanCheckoutAsync(h.UserId, Plan.StarterCode, "127.0.0.1");
        var callback = Callback(checkout.Data!.TxnRef, 50_000_000);

        var first = await h.Billing.ProcessCallbackAsync(callback);
        var expiryAfterFirst = (await h.Fixture.Db.CompanyProfiles.AsNoTracking()
            .SingleAsync(c => c.Id == h.Company.Id)).PlanExpiresAt;
        var second = await h.Billing.ProcessCallbackAsync(callback);

        Assert.True(first.Granted);
        Assert.Equal("02", second.RspCode);
        Assert.False(second.Granted);
        Assert.Equal(
            expiryAfterFirst,
            (await h.Fixture.Db.CompanyProfiles.AsNoTracking().SingleAsync(c => c.Id == h.Company.Id)).PlanExpiresAt);
    }

    [Fact]
    public async Task BuyingSameActivePlan_RenewsFromCurrentExpiry()
    {
        await using var h = await CreateHarnessAsync();
        var first = await h.Billing.CreateEmployerPlanCheckoutAsync(h.UserId, Plan.StarterCode, "127.0.0.1");
        await h.Billing.ProcessCallbackAsync(Callback(first.Data!.TxnRef, 50_000_000));

        h.Clock.Advance(TimeSpan.FromDays(10));
        var second = await h.Billing.CreateEmployerPlanCheckoutAsync(h.UserId, Plan.StarterCode, "127.0.0.1");
        await h.Billing.ProcessCallbackAsync(Callback(second.Data!.TxnRef, 50_000_000));

        var company = await h.Fixture.Db.CompanyProfiles.AsNoTracking().SingleAsync(c => c.Id == h.Company.Id);
        Assert.Equal(Start.UtcDateTime.AddDays(60), company.PlanExpiresAt);
        Assert.Equal(Start.UtcDateTime, company.PlanStartedAt);
    }

    [Fact]
    public async Task BuyingDifferentPlan_ReplacesImmediately()
    {
        await using var h = await CreateHarnessAsync();
        var first = await h.Billing.CreateEmployerPlanCheckoutAsync(h.UserId, Plan.StarterCode, "127.0.0.1");
        await h.Billing.ProcessCallbackAsync(Callback(first.Data!.TxnRef, 50_000_000));

        h.Clock.Advance(TimeSpan.FromDays(10));
        var second = await h.Billing.CreateEmployerPlanCheckoutAsync(h.UserId, Plan.GrowthCode, "127.0.0.1");
        await h.Billing.ProcessCallbackAsync(Callback(second.Data!.TxnRef, 150_000_000));

        var company = await h.Fixture.Db.CompanyProfiles.AsNoTracking().SingleAsync(c => c.Id == h.Company.Id);
        var growth = await h.Fixture.Db.Plans.AsNoTracking().SingleAsync(p => p.Code == Plan.GrowthCode);
        Assert.Equal(growth.Id, company.PlanId);
        Assert.Equal(Start.UtcDateTime.AddDays(10), company.PlanStartedAt);
        Assert.Equal(Start.UtcDateTime.AddDays(40), company.PlanExpiresAt);
    }

    [Fact]
    public async Task WrongAmount_GrantsNothingAndLeavesPaymentPending()
    {
        await using var h = await CreateHarnessAsync();
        var checkout = await h.Billing.CreateEmployerPlanCheckoutAsync(h.UserId, Plan.StarterCode, "127.0.0.1");

        var result = await h.Billing.ProcessCallbackAsync(Callback(checkout.Data!.TxnRef, 1));

        Assert.Equal("04", result.RspCode);
        Assert.False(result.Granted);
        Assert.Equal(PaymentStatus.Pending, (await PaymentAsync(h, checkout.Data.TxnRef)).Status);
        Assert.Null((await h.Fixture.Db.CompanyProfiles.AsNoTracking().SingleAsync(c => c.Id == h.Company.Id)).PlanId);
    }

    [Fact]
    public async Task FailedGatewayResponse_MarksPaymentFailedWithoutGrant()
    {
        await using var h = await CreateHarnessAsync();
        var checkout = await h.Billing.CreateEmployerPlanCheckoutAsync(h.UserId, Plan.StarterCode, "127.0.0.1");

        var result = await h.Billing.ProcessCallbackAsync(
            Callback(checkout.Data!.TxnRef, 50_000_000, responseCode: "24", transactionStatus: "02"));

        Assert.Equal("00", result.RspCode);
        Assert.False(result.Granted);
        var payment = await PaymentAsync(h, checkout.Data.TxnRef);
        Assert.Equal(PaymentStatus.Failed, payment.Status);
        Assert.Equal("24", payment.VnpResponseCode);
    }

    [Fact]
    public async Task InvalidSignature_ChangesNothing()
    {
        await using var h = await CreateHarnessAsync();
        var checkout = await h.Billing.CreateEmployerPlanCheckoutAsync(h.UserId, Plan.StarterCode, "127.0.0.1");
        var callback = Callback(checkout.Data!.TxnRef, 50_000_000);
        callback["vnp_Amount"] = "7";

        var result = await h.Billing.ProcessCallbackAsync(callback);

        Assert.Equal("97", result.RspCode);
        Assert.Equal(PaymentStatus.Pending, (await PaymentAsync(h, checkout.Data.TxnRef)).Status);
    }

    [Fact]
    public async Task LateSuccessCallback_GrantsAndRecordsGatewayResult()
    {
        await using var h = await CreateHarnessAsync();
        var checkout = await h.Billing.CreateEmployerPlanCheckoutAsync(h.UserId, Plan.StarterCode, "127.0.0.1");
        h.Clock.Advance(TimeSpan.FromMinutes(16));

        var result = await h.Billing.ProcessCallbackAsync(Callback(checkout.Data!.TxnRef, 50_000_000));

        Assert.Equal("00", result.RspCode);
        Assert.True(result.Granted);
        var payment = await PaymentAsync(h, checkout.Data!.TxnRef);
        Assert.Equal(PaymentStatus.Paid, payment.Status);
        Assert.Equal("14000001", payment.VnpTransactionNo);
        Assert.Equal("00", payment.VnpResponseCode);
        var company = await h.Fixture.Db.CompanyProfiles.AsNoTracking()
            .SingleAsync(c => c.Id == h.Company.Id);
        Assert.Equal(Start.UtcDateTime.AddMinutes(16).AddDays(30), company.PlanExpiresAt);
    }

    [Fact]
    public async Task LateFailureCallback_ExpiresAndRecordsGatewayResult()
    {
        await using var h = await CreateHarnessAsync();
        var checkout = await h.Billing.CreateEmployerPlanCheckoutAsync(h.UserId, Plan.StarterCode, "127.0.0.1");
        h.Clock.Advance(TimeSpan.FromMinutes(16));

        var result = await h.Billing.ProcessCallbackAsync(
            Callback(checkout.Data!.TxnRef, 50_000_000, responseCode: "24", transactionStatus: "02"));

        Assert.Equal("00", result.RspCode);
        Assert.False(result.Granted);
        var payment = await PaymentAsync(h, checkout.Data!.TxnRef);
        Assert.Equal(PaymentStatus.Expired, payment.Status);
        Assert.Equal("14000001", payment.VnpTransactionNo);
    }

    [Fact]
    public async Task FailedCallback_ThenSuccessCallback_Grants()
    {
        await using var h = await CreateHarnessAsync();
        var checkout = await h.Billing.CreateEmployerPlanCheckoutAsync(h.UserId, Plan.StarterCode, "127.0.0.1");
        await h.Billing.ProcessCallbackAsync(
            Callback(checkout.Data!.TxnRef, 50_000_000, responseCode: "24", transactionStatus: "02"));
        Assert.Equal(PaymentStatus.Failed, (await PaymentAsync(h, checkout.Data!.TxnRef)).Status);

        var result = await h.Billing.ProcessCallbackAsync(Callback(checkout.Data!.TxnRef, 50_000_000));

        Assert.True(result.Granted);
        Assert.Equal(PaymentStatus.Paid, (await PaymentAsync(h, checkout.Data!.TxnRef)).Status);
        var company = await h.Fixture.Db.CompanyProfiles.AsNoTracking()
            .SingleAsync(c => c.Id == h.Company.Id);
        Assert.Equal(Start.UtcDateTime.AddDays(30), company.PlanExpiresAt);
    }

    [Fact]
    public async Task WrongCurrencyCallback_RejectsAndLeavesPending()
    {
        await using var h = await CreateHarnessAsync();
        var checkout = await h.Billing.CreateEmployerPlanCheckoutAsync(h.UserId, Plan.StarterCode, "127.0.0.1");

        var result = await h.Billing.ProcessCallbackAsync(
            Callback(checkout.Data!.TxnRef, 50_000_000, currCode: "USD"));

        Assert.False(result.Granted);
        Assert.Equal(PaymentStatus.Pending, (await PaymentAsync(h, checkout.Data!.TxnRef)).Status);
    }

    [Fact]
    public async Task MissingCurrencyCallback_AcceptsTheVndDefault()
    {
        await using var h = await CreateHarnessAsync();
        var checkout = await h.Billing.CreateEmployerPlanCheckoutAsync(h.UserId, Plan.StarterCode, "127.0.0.1");

        var result = await h.Billing.ProcessCallbackAsync(
            Callback(checkout.Data!.TxnRef, 50_000_000, currCode: null));

        Assert.True(result.Granted);
        Assert.Equal(PaymentStatus.Paid, (await PaymentAsync(h, checkout.Data!.TxnRef)).Status);
    }

    [Fact]
    public async Task WrongMerchantCallback_RejectsAndLeavesPending()
    {
        await using var h = await CreateHarnessAsync();
        var checkout = await h.Billing.CreateEmployerPlanCheckoutAsync(h.UserId, Plan.StarterCode, "127.0.0.1");

        var result = await h.Billing.ProcessCallbackAsync(
            Callback(checkout.Data!.TxnRef, 50_000_000, tmnCode: "OTHERCODE"));

        Assert.False(result.Granted);
        Assert.Equal(PaymentStatus.Pending, (await PaymentAsync(h, checkout.Data!.TxnRef)).Status);
    }

    [Fact]
    public async Task NotConfigured_ReturnsFriendlyError()
    {
        await using var h = await CreateHarnessAsync(configured: false);

        var result = await h.Billing.CreateEmployerPlanCheckoutAsync(h.UserId, Plan.StarterCode, "127.0.0.1");

        Assert.False(result.Success);
        Assert.Contains("not configured", result.Errors.Single(), StringComparison.OrdinalIgnoreCase);
        Assert.Empty(h.Fixture.Db.Payments);
    }

    [Fact]
    public async Task NonOwner_CannotBuy()
    {
        await using var h = await CreateHarnessAsync(owner: false);

        var result = await h.Billing.CreateEmployerPlanCheckoutAsync(h.UserId, Plan.StarterCode, "127.0.0.1");

        Assert.False(result.Success);
        Assert.Equal(hotjob.Services.Common.ServiceErrorType.Unauthorized, result.ErrorType);
    }

    [Fact]
    public async Task FeaturedCheckout_GrantsSevenDays()
    {
        await using var h = await CreateHarnessAsync();
        var job = new JobPosting
        {
            CompanyProfileId = h.Company.Id,
            Title = "Backend",
            Description = "Build",
            Status = JobStatus.Published
        };
        h.Fixture.Db.JobPostings.Add(job);
        await h.Fixture.Db.SaveChangesAsync();

        var checkout = await h.Billing.CreateFeaturedCheckoutAsync(h.UserId, job.Id, "127.0.0.1");
        var result = await h.Billing.ProcessCallbackAsync(Callback(checkout.Data!.TxnRef, 20_000_000));

        Assert.True(result.Granted);
        var featured = await h.Fixture.Db.JobPostings.AsNoTracking().SingleAsync(j => j.Id == job.Id);
        Assert.Equal(Start.UtcDateTime.AddDays(7), featured.FeaturedUntil);
    }

    [Fact]
    public async Task CandidatePremiumCheckout_GrantsThirtyDaysAndBoost()
    {
        await using var h = await CreateHarnessAsync();
        var user = await h.Fixture.SeedUserAsync("candidate@example.com", "Str0ng!Pass1", AppRoles.Candidate);
        var candidate = new Candidate { UserId = user.Id, FullName = "Candidate" };
        h.Fixture.Db.Candidates.Add(candidate);
        await h.Fixture.Db.SaveChangesAsync();

        var checkout = await h.Billing.CreateCandidatePremiumCheckoutAsync(
            user.Id, Plan.PremiumMonthlyCode, "127.0.0.1");
        var result = await h.Billing.ProcessCallbackAsync(Callback(checkout.Data!.TxnRef, 9_900_000));

        Assert.True(result.Granted);
        var profile = await h.Fixture.Db.Candidates.AsNoTracking().SingleAsync(c => c.Id == candidate.Id);
        Assert.Equal(Start.UtcDateTime, profile.PremiumStartedAt);
        Assert.Equal(Start.UtcDateTime.AddDays(30), profile.PremiumUntil);
        Assert.Equal(profile.PremiumUntil, profile.BoostUntil);
    }

    [Fact]
    public async Task FreePlan_IsNotPurchasable()
    {
        await using var h = await CreateHarnessAsync();

        var result = await h.Billing.CreateEmployerPlanCheckoutAsync(h.UserId, Plan.FreeCode, "127.0.0.1");

        Assert.False(result.Success);
        Assert.Empty(h.Fixture.Db.Payments);
    }

    // ------------------------------------------------------------------ audit regressions

    private sealed class ScriptedVnPay(VnPayService inner) : IVnPayService
    {
        public VnPayRefundResult RefundResult { get; set; } = new(true, "00", "Success", "14700001", "05");
        public Exception? RefundThrow { get; set; }
        public Func<Task>? OnRefundAsync { get; set; }
        public List<string?> RefundRequestIds { get; } = [];
        public bool IsConfigured => inner.IsConfigured;
        public string? TmnCode => inner.TmnCode;
        public string CreatePaymentUrl(Payment payment, string clientIp, DateTimeOffset now) =>
            inner.CreatePaymentUrl(payment, clientIp, now);
        public VnPayCallbackResult ValidateCallback(IReadOnlyDictionary<string, string?> query) =>
            inner.ValidateCallback(query);
        public async Task<VnPayRefundResult> RefundAsync(
            Payment payment, string createdBy, DateTimeOffset now, CancellationToken cancellationToken = default)
        {
            RefundRequestIds.Add(payment.VnpRefundRequestId);
            if (OnRefundAsync is not null)
            {
                await OnRefundAsync();
            }

            return RefundThrow is null ? RefundResult : throw RefundThrow;
        }
    }

    private sealed class ThrowingVnPay : IVnPayService
    {
        public bool IsConfigured => true;
        public string CreatePaymentUrl(Payment payment, string clientIp, DateTimeOffset now) =>
            throw new InvalidOperationException("gateway url unavailable");
        public VnPayCallbackResult ValidateCallback(IReadOnlyDictionary<string, string?> query) =>
            throw new NotSupportedException();
        public Task<VnPayRefundResult> RefundAsync(
            Payment payment, string createdBy, DateTimeOffset now, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private static BillingService BillingWith(
        TestFixture fx, IVnPayService vnPay, FakeTimeProvider clock, BillingOptions? options = null) =>
        new(fx.Db, vnPay, Options.Create(options ?? new BillingOptions { FeaturedPrice = 200_000, FeaturedDays = 7 }),
            clock, NullLogger<BillingService>.Instance);

    private async Task<JobPosting> SeedJobAsync(Harness h)
    {
        var job = new JobPosting
        {
            CompanyProfileId = h.Company.Id,
            Title = "Backend",
            Description = "Build",
            Status = JobStatus.Published
        };
        h.Fixture.Db.JobPostings.Add(job);
        await h.Fixture.Db.SaveChangesAsync();
        return job;
    }

    [Fact]
    public async Task FeaturedCallback_JobDeletedAfterCheckout_RefundsInsteadOfSilentPaid()
    {
        await using var h = await CreateHarnessAsync();
        var job = await SeedJobAsync(h);
        var checkout = await h.Billing.CreateFeaturedCheckoutAsync(h.UserId, job.Id, "127.0.0.1");
        h.Fixture.Db.JobPostings.Remove(job);
        await h.Fixture.Db.SaveChangesAsync();

        var fake = new ScriptedVnPay(h.VnPay);
        var billing = BillingWith(h.Fixture, fake, h.Clock);
        var result = await billing.ProcessCallbackAsync(Callback(checkout.Data!.TxnRef, 20_000_000));

        Assert.False(result.Granted);
        var payment = await PaymentAsync(h, checkout.Data!.TxnRef);
        Assert.Equal(PaymentStatus.Refunded, payment.Status);
        Assert.Equal("14700001", payment.VnpRefundTransactionNo);
    }

    [Fact]
    public async Task FeaturedCallback_JobDeletedAndRefundRefused_FlagsRefundRequired()
    {
        await using var h = await CreateHarnessAsync();
        var job = await SeedJobAsync(h);
        var checkout = await h.Billing.CreateFeaturedCheckoutAsync(h.UserId, job.Id, "127.0.0.1");
        h.Fixture.Db.JobPostings.Remove(job);
        await h.Fixture.Db.SaveChangesAsync();

        var fake = new ScriptedVnPay(h.VnPay)
        {
            RefundResult = new VnPayRefundResult(true, "94", "duplicate", null, null)
        };
        var billing = BillingWith(h.Fixture, fake, h.Clock);
        var result = await billing.ProcessCallbackAsync(Callback(checkout.Data!.TxnRef, 20_000_000));

        Assert.False(result.Granted);
        Assert.Equal("97", result.RspCode);
        var payment = await PaymentAsync(h, checkout.Data!.TxnRef);
        Assert.Equal(PaymentStatus.Paid, payment.Status);
        Assert.Equal("Refund required: job deleted", payment.Note);
    }

    [Fact]
    public async Task CreateCheckout_WhenUrlBuildingThrows_NoPaymentRowPersists()
    {
        await using var h = await CreateHarnessAsync();
        var billing = BillingWith(h.Fixture, new ThrowingVnPay(), h.Clock);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => billing.CreateEmployerPlanCheckoutAsync(h.UserId, Plan.StarterCode, "127.0.0.1"));

        Assert.Empty(await h.Fixture.Db.Payments.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task CreateCheckout_SecondCallReusesInWindowPending()
    {
        await using var h = await CreateHarnessAsync();

        var first = await h.Billing.CreateEmployerPlanCheckoutAsync(h.UserId, Plan.StarterCode, "127.0.0.1");
        var second = await h.Billing.CreateEmployerPlanCheckoutAsync(h.UserId, Plan.StarterCode, "127.0.0.1");

        Assert.Equal(first.Data!.TxnRef, second.Data!.TxnRef);
        Assert.Single(await h.Fixture.Db.Payments.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task FractionalFeaturedPrice_FailsCheckoutWithoutPaymentRow()
    {
        await using var h = await CreateHarnessAsync();
        var job = await SeedJobAsync(h);
        var billing = BillingWith(h.Fixture, h.VnPay, h.Clock,
            new BillingOptions { FeaturedPrice = 100.50m, FeaturedDays = 7 });

        var result = await billing.CreateFeaturedCheckoutAsync(h.UserId, job.Id, "127.0.0.1");

        Assert.False(result.Success);
        Assert.Equal(hotjob.Services.Common.ServiceErrorType.Validation, result.ErrorType);
        Assert.Empty(await h.Fixture.Db.Payments.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task PlanDurationEditedAfterCheckout_GrantsSnapshottedDuration()
    {
        await using var h = await CreateHarnessAsync();
        var checkout = await h.Billing.CreateEmployerPlanCheckoutAsync(h.UserId, Plan.StarterCode, "127.0.0.1");
        var plan = await h.Fixture.Db.Plans.SingleAsync(p => p.Code == Plan.StarterCode);
        plan.DurationDays = 60;
        await h.Fixture.Db.SaveChangesAsync();

        var result = await h.Billing.ProcessCallbackAsync(Callback(checkout.Data!.TxnRef, 50_000_000));

        Assert.True(result.Granted);
        var company = await h.Fixture.Db.CompanyProfiles.AsNoTracking()
            .SingleAsync(c => c.Id == h.Company.Id);
        Assert.Equal(Start.UtcDateTime.AddDays(30), company.PlanExpiresAt);
    }

    [Fact]
    public async Task StaleSecondGrant_RetriesOnceAndStacksBothPayments()
    {
        await using var h = await CreateHarnessAsync();
        var starter = await h.Fixture.Db.Plans.AsNoTracking().SingleAsync(p => p.Code == Plan.StarterCode);
        foreach (var txnRef in new[] { "HJP800000001", "HJP800000002" })
        {
            h.Fixture.Db.Payments.Add(new Payment
            {
                PayerUserId = h.UserId,
                CompanyProfileId = h.Company.Id,
                PlanId = starter.Id,
                Purpose = PaymentPurpose.EmployerPlan,
                Amount = 500_000,
                DurationDaysSnapshot = starter.DurationDays,
                Status = PaymentStatus.Pending,
                CreatedAt = Start.UtcDateTime,
                VnpTxnRef = txnRef
            });
        }

        await h.Fixture.Db.SaveChangesAsync();

        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(h.Fixture.Connection).Options;
        await using var secondContext = new ApplicationDbContext(options);
        _ = await secondContext.CompanyProfiles.SingleAsync(c => c.Id == h.Company.Id);

        var first = await h.Billing.ProcessCallbackAsync(Callback("HJP800000001", 50_000_000));
        Assert.True(first.Granted);

        var secondBilling = new BillingService(
            secondContext, h.VnPay,
            Options.Create(new BillingOptions { FeaturedPrice = 200_000, FeaturedDays = 7 }),
            h.Clock, NullLogger<BillingService>.Instance);
        var second = await secondBilling.ProcessCallbackAsync(Callback("HJP800000002", 50_000_000));

        Assert.True(second.Granted);
        var company = await h.Fixture.Db.CompanyProfiles.AsNoTracking()
            .SingleAsync(c => c.Id == h.Company.Id);
        Assert.Equal(Start.UtcDateTime.AddDays(60), company.PlanExpiresAt);
        Assert.All(
            await h.Fixture.Db.Payments.AsNoTracking().ToListAsync(),
            payment => Assert.Equal(PaymentStatus.Paid, payment.Status));
    }

    [Fact]
    public async Task PaymentExpiry_ExpiresOnlyStalePendingPayments()
    {
        await using var h = await CreateHarnessAsync();
        var starterId = await h.Fixture.Db.Plans.Where(p => p.Code == Plan.StarterCode).Select(p => p.Id).SingleAsync();
        h.Fixture.Db.Payments.AddRange(
            new Payment
            {
                PayerUserId = h.UserId, CompanyProfileId = h.Company.Id, PlanId = starterId,
                Purpose = PaymentPurpose.EmployerPlan, Amount = 500_000, Status = PaymentStatus.Pending,
                CreatedAt = Start.UtcDateTime.AddHours(-1), VnpTxnRef = "HJEXPIRE0001"
            },
            new Payment
            {
                PayerUserId = h.UserId, CompanyProfileId = h.Company.Id, PlanId = starterId,
                Purpose = PaymentPurpose.EmployerPlan, Amount = 500_000, Status = PaymentStatus.Pending,
                CreatedAt = Start.UtcDateTime, VnpTxnRef = "HJEXPIRE0002"
            },
            new Payment
            {
                PayerUserId = h.UserId, CompanyProfileId = h.Company.Id, PlanId = starterId,
                Purpose = PaymentPurpose.EmployerPlan, Amount = 500_000, Status = PaymentStatus.Paid,
                CreatedAt = Start.UtcDateTime.AddHours(-1), PaidAt = Start.UtcDateTime.AddHours(-1),
                VnpTxnRef = "HJEXPIRE0003"
            });
        await h.Fixture.Db.SaveChangesAsync();
        h.Fixture.Db.ChangeTracker.Clear();

        var expired = await PaymentExpiryService.ExpireAsync(
            h.Fixture.Db, Start.UtcDateTime.AddMinutes(-15));

        Assert.Equal(1, expired);
        Assert.Equal(PaymentStatus.Expired,
            (await h.Fixture.Db.Payments.AsNoTracking().SingleAsync(p => p.VnpTxnRef == "HJEXPIRE0001")).Status);
        Assert.Equal(PaymentStatus.Pending,
            (await h.Fixture.Db.Payments.AsNoTracking().SingleAsync(p => p.VnpTxnRef == "HJEXPIRE0002")).Status);
        Assert.Equal(PaymentStatus.Paid,
            (await h.Fixture.Db.Payments.AsNoTracking().SingleAsync(p => p.VnpTxnRef == "HJEXPIRE0003")).Status);
    }

    [Fact]
    public async Task DuplicateQueryParameter_IpnRejectsWithoutGranting()
    {
        await using var h = await CreateHarnessAsync();
        var checkout = await h.Billing.CreateEmployerPlanCheckoutAsync(h.UserId, Plan.StarterCode, "127.0.0.1");
        var callback = Callback(checkout.Data!.TxnRef, 50_000_000);
        var query = string.Join("&", callback.Select(pair => $"{pair.Key}={pair.Value}"))
            + "&vnp_Amount=1";
        var httpContext = new DefaultHttpContext();
        httpContext.Request.QueryString = new QueryString("?" + query);
        var controller = new VnPayController(h.Billing)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext }
        };

        var result = await controller.Ipn(CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result);
        Assert.Equal("97", (string?)ok.Value!.GetType().GetProperty("RspCode")!.GetValue(ok.Value));
        Assert.Equal(PaymentStatus.Pending, (await PaymentAsync(h, checkout.Data!.TxnRef)).Status);
    }

    [Fact]
    public async Task FeaturedCallback_CrashAfterRefundClaim_ReplayResumesSameRequestId()
    {
        await using var h = await CreateHarnessAsync();
        var job = await SeedJobAsync(h);
        var checkout = await h.Billing.CreateFeaturedCheckoutAsync(h.UserId, job.Id, "127.0.0.1");
        h.Fixture.Db.JobPostings.Remove(job);
        await h.Fixture.Db.SaveChangesAsync();

        var fake = new ScriptedVnPay(h.VnPay)
        {
            RefundThrow = new HttpRequestException("timeout after claim")
        };
        var billing = BillingWith(h.Fixture, fake, h.Clock);
        var first = await billing.ProcessCallbackAsync(Callback(checkout.Data!.TxnRef, 20_000_000));

        Assert.False(first.Granted);
        var stuck = await PaymentAsync(h, checkout.Data!.TxnRef);
        Assert.Equal(PaymentStatus.Refunding, stuck.Status);
        Assert.Equal("Refund required: job deleted", stuck.Note);
        Assert.False(string.IsNullOrWhiteSpace(stuck.VnpRefundRequestId));

        fake.RefundThrow = null;
        var replay = await billing.ProcessCallbackAsync(Callback(checkout.Data!.TxnRef, 20_000_000));

        Assert.False(replay.Granted);
        var payment = await PaymentAsync(h, checkout.Data!.TxnRef);
        Assert.Equal(PaymentStatus.Refunded, payment.Status);
        Assert.Null(payment.Note);
        Assert.Equal(2, fake.RefundRequestIds.Count);
        Assert.Equal(stuck.VnpRefundRequestId, fake.RefundRequestIds[0]);
        Assert.Equal(stuck.VnpRefundRequestId, fake.RefundRequestIds[1]);
    }

    [Fact]
    public async Task FeaturedCallback_PaidWithRefundNote_ReplayRerunsRefund()
    {
        await using var h = await CreateHarnessAsync();
        var job = await SeedJobAsync(h);
        var checkout = await h.Billing.CreateFeaturedCheckoutAsync(h.UserId, job.Id, "127.0.0.1");
        h.Fixture.Db.JobPostings.Remove(job);
        await h.Fixture.Db.SaveChangesAsync();

        var fake = new ScriptedVnPay(h.VnPay)
        {
            RefundResult = new VnPayRefundResult(true, "94", "duplicate", null, null)
        };
        var billing = BillingWith(h.Fixture, fake, h.Clock);
        await billing.ProcessCallbackAsync(Callback(checkout.Data!.TxnRef, 20_000_000));
        var refused = await PaymentAsync(h, checkout.Data!.TxnRef);
        Assert.Equal(PaymentStatus.Paid, refused.Status);
        Assert.Equal("Refund required: job deleted", refused.Note);

        fake.RefundResult = new VnPayRefundResult(true, "00", "Success", "14700001", "05");
        var replay = await billing.ProcessCallbackAsync(Callback(checkout.Data!.TxnRef, 20_000_000));

        Assert.False(replay.Granted);
        var payment = await PaymentAsync(h, checkout.Data!.TxnRef);
        Assert.Equal(PaymentStatus.Refunded, payment.Status);
        Assert.Equal(2, fake.RefundRequestIds.Count);
        Assert.Equal(fake.RefundRequestIds[0], fake.RefundRequestIds[1]);
    }

    [Fact]
    public async Task FeaturedCallback_LeaseHeldByOtherHolder_Replies97WithoutCallingGateway()
    {
        await using var h = await CreateHarnessAsync();
        var leaseExpiry = Start.UtcDateTime.AddMinutes(2);
        h.Fixture.Db.Payments.Add(new Payment
        {
            PayerUserId = h.UserId, CompanyProfileId = h.Company.Id,
            Purpose = PaymentPurpose.EmployerFeatured, Amount = 200_000, Status = PaymentStatus.Refunding,
            CreatedAt = Start.UtcDateTime, PaidAt = Start.UtcDateTime, VnpTxnRef = "HJLEASE00001",
            VnpTransactionNo = "14000001", Note = "Refund required: job deleted",
            VnpRefundRequestId = "0123456789abcdef0123456789abcdef", RefundLeaseExpiresAt = leaseExpiry
        });
        await h.Fixture.Db.SaveChangesAsync();
        h.Fixture.Db.ChangeTracker.Clear();

        var fake = new ScriptedVnPay(h.VnPay);
        var billing = BillingWith(h.Fixture, fake, h.Clock);
        var result = await billing.ProcessCallbackAsync(Callback("HJLEASE00001", 20_000_000));

        Assert.Equal("97", result.RspCode);
        Assert.False(result.Granted);
        Assert.Empty(fake.RefundRequestIds);
        var stored = await PaymentAsync(h, "HJLEASE00001");
        Assert.Equal(PaymentStatus.Refunding, stored.Status);
        Assert.Equal(leaseExpiry, stored.RefundLeaseExpiresAt);
    }

    [Fact]
    public async Task FeaturedCallback_StaleClaimLoser_Replies97WithoutCallingGateway()
    {
        await using var h = await CreateHarnessAsync();
        h.Fixture.Db.Payments.Add(new Payment
        {
            PayerUserId = h.UserId, CompanyProfileId = h.Company.Id,
            Purpose = PaymentPurpose.EmployerFeatured, Amount = 200_000, Status = PaymentStatus.Paid,
            CreatedAt = Start.UtcDateTime, PaidAt = Start.UtcDateTime, VnpTxnRef = "HJCLAIM00001",
            VnpTransactionNo = "14000001", Note = "Refund required: job deleted",
            VnpRefundRequestId = "0123456789abcdef0123456789abcdef"
        });
        await h.Fixture.Db.SaveChangesAsync();
        h.Fixture.Db.ChangeTracker.Clear();

        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(h.Fixture.Connection).Options;
        await using var staleContext = new ApplicationDbContext(options);
        _ = await staleContext.Payments.Include(row => row.Plan)
            .SingleAsync(p => p.VnpTxnRef == "HJCLAIM00001");

        var winnerFake = new ScriptedVnPay(h.VnPay);
        var winner = BillingWith(h.Fixture, winnerFake, h.Clock);
        var winnerResult = await winner.ProcessCallbackAsync(Callback("HJCLAIM00001", 20_000_000));
        Assert.Equal("00", winnerResult.RspCode);
        Assert.Single(winnerFake.RefundRequestIds);
        h.Fixture.Db.ChangeTracker.Clear();

        var loserFake = new ScriptedVnPay(h.VnPay);
        var loser = new BillingService(
            staleContext, loserFake,
            Options.Create(new BillingOptions { FeaturedPrice = 200_000, FeaturedDays = 7 }),
            h.Clock, NullLogger<BillingService>.Instance);
        var result = await loser.ProcessCallbackAsync(Callback("HJCLAIM00001", 20_000_000));

        Assert.Equal("97", result.RspCode);
        Assert.False(result.Granted);
        Assert.Empty(loserFake.RefundRequestIds);
        Assert.Equal(PaymentStatus.Refunded, (await PaymentAsync(h, "HJCLAIM00001")).Status);
    }

    [Fact]
    public async Task PlanCallback_CompanyGoneAfterCheckout_RefundsWithNoteThenReplayRefunds()
    {
        await using var h = await CreateHarnessAsync();
        var checkout = await h.Billing.CreateEmployerPlanCheckoutAsync(h.UserId, Plan.StarterCode, "127.0.0.1");
        h.Clock.Advance(TimeSpan.FromMinutes(16));

        // FK Restrict blocks normal deletion; the raw delete simulates the dangling row
        // the grant NotFound guard exists for.
        await h.Fixture.Db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = OFF");
        try
        {
            await h.Fixture.Db.Database.ExecuteSqlRawAsync(
                "DELETE FROM CompanyProfiles WHERE Id = {0}", h.Company.Id);
        }
        finally
        {
            await h.Fixture.Db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = ON");
        }

        h.Fixture.Db.ChangeTracker.Clear();

        var fake = new ScriptedVnPay(h.VnPay)
        {
            RefundResult = new VnPayRefundResult(true, "94", "duplicate", null, null)
        };
        var billing = BillingWith(h.Fixture, fake, h.Clock);
        var first = await billing.ProcessCallbackAsync(Callback(checkout.Data!.TxnRef, 50_000_000));

        Assert.False(first.Granted);
        Assert.Equal("97", first.RspCode);
        var refused = await PaymentAsync(h, checkout.Data.TxnRef);
        Assert.Equal(PaymentStatus.Paid, refused.Status);
        Assert.Equal("Refund required: plan could not be granted", refused.Note);
        Assert.False(string.IsNullOrWhiteSpace(refused.VnpRefundRequestId));

        fake.RefundResult = new VnPayRefundResult(true, "00", "Success", "14700001", "05");
        var replay = await billing.ProcessCallbackAsync(Callback(checkout.Data!.TxnRef, 50_000_000));

        Assert.False(replay.Granted);
        var payment = await PaymentAsync(h, checkout.Data.TxnRef);
        Assert.Equal(PaymentStatus.Refunded, payment.Status);
        Assert.Null(payment.Note);
        Assert.Equal("14700001", payment.VnpRefundTransactionNo);
        Assert.Equal(2, fake.RefundRequestIds.Count);
        Assert.Equal(fake.RefundRequestIds[0], fake.RefundRequestIds[1]);
    }

    [Fact]
    public async Task PremiumCallback_CandidateGoneAfterCheckout_Refunds()
    {
        await using var h = await CreateHarnessAsync();
        var user = await h.Fixture.SeedUserAsync("candidate@example.com", "Str0ng!Pass1", AppRoles.Candidate);
        var candidate = new Candidate { UserId = user.Id, FullName = "Candidate" };
        h.Fixture.Db.Candidates.Add(candidate);
        await h.Fixture.Db.SaveChangesAsync();

        var checkout = await h.Billing.CreateCandidatePremiumCheckoutAsync(
            user.Id, Plan.PremiumMonthlyCode, "127.0.0.1");

        await h.Fixture.Db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = OFF");
        try
        {
            await h.Fixture.Db.Database.ExecuteSqlRawAsync(
                "DELETE FROM Candidates WHERE Id = {0}", candidate.Id);
        }
        finally
        {
            await h.Fixture.Db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = ON");
        }

        h.Fixture.Db.ChangeTracker.Clear();

        var fake = new ScriptedVnPay(h.VnPay);
        var billing = BillingWith(h.Fixture, fake, h.Clock);
        var result = await billing.ProcessCallbackAsync(Callback(checkout.Data!.TxnRef, 9_900_000));

        Assert.False(result.Granted);
        var payment = await PaymentAsync(h, checkout.Data.TxnRef);
        Assert.Equal(PaymentStatus.Refunded, payment.Status);
        Assert.Equal("14700001", payment.VnpRefundTransactionNo);
        Assert.Single(fake.RefundRequestIds);
    }

    [Fact]
    public async Task EmployerCheckout_SnapshotsQuota_SurvivesPlanQuotaEditAfterGrant()
    {
        await using var h = await CreateHarnessAsync();
        var checkout = await h.Billing.CreateEmployerPlanCheckoutAsync(h.UserId, Plan.StarterCode, "127.0.0.1");
        Assert.Equal(5, (await PaymentAsync(h, checkout.Data!.TxnRef)).JobQuotaSnapshot);

        var result = await h.Billing.ProcessCallbackAsync(Callback(checkout.Data.TxnRef, 50_000_000));
        Assert.True(result.Granted);

        var plan = await h.Fixture.Db.Plans.SingleAsync(p => p.Code == Plan.StarterCode);
        plan.JobQuota = 1;
        await h.Fixture.Db.SaveChangesAsync();
        h.Fixture.Db.ChangeTracker.Clear();

        var entitlement = await new EntitlementService(h.Fixture.Db, h.Clock).GetForUserAsync(h.UserId);
        Assert.NotNull(entitlement);
        Assert.Equal(Plan.StarterCode, entitlement!.PlanCode);
        Assert.Equal(5, entitlement.JobQuota);
    }

    [Fact]
    public async Task NewCheckout_SupersedesDifferingPending_OldCallbackRefundsInsteadOfGranting()
    {
        await using var h = await CreateHarnessAsync();
        var first = await h.Billing.CreateEmployerPlanCheckoutAsync(h.UserId, Plan.StarterCode, "127.0.0.1");
        var second = await h.Billing.CreateEmployerPlanCheckoutAsync(h.UserId, Plan.GrowthCode, "127.0.0.1");

        var superseded = await PaymentAsync(h, first.Data!.TxnRef);
        Assert.Equal(PaymentStatus.Expired, superseded.Status);
        Assert.Equal("Superseded by a newer checkout", superseded.Note);
        Assert.Equal(PaymentStatus.Pending, (await PaymentAsync(h, second.Data!.TxnRef)).Status);

        var fake = new ScriptedVnPay(h.VnPay);
        var billing = BillingWith(h.Fixture, fake, h.Clock);
        var oldCallback = await billing.ProcessCallbackAsync(Callback(first.Data.TxnRef, 50_000_000));

        Assert.False(oldCallback.Granted);
        Assert.Equal(PaymentStatus.Refunded, (await PaymentAsync(h, first.Data.TxnRef)).Status);
        Assert.Null((await h.Fixture.Db.CompanyProfiles.AsNoTracking()
            .SingleAsync(c => c.Id == h.Company.Id)).PlanId);

        var newCallback = await billing.ProcessCallbackAsync(Callback(second.Data.TxnRef, 150_000_000));

        Assert.True(newCallback.Granted);
        var growth = await h.Fixture.Db.Plans.AsNoTracking().SingleAsync(p => p.Code == Plan.GrowthCode);
        Assert.Equal(growth.Id, (await h.Fixture.Db.CompanyProfiles.AsNoTracking()
            .SingleAsync(c => c.Id == h.Company.Id)).PlanId);
    }

    [Fact]
    public async Task FeaturedCheckout_DraftJob_IsRejectedWithoutPayment()
    {
        await using var h = await CreateHarnessAsync();
        var job = await SeedJobAsync(h);
        job.Status = JobStatus.Draft;
        await h.Fixture.Db.SaveChangesAsync();
        h.Fixture.Db.ChangeTracker.Clear();

        var result = await h.Billing.CreateFeaturedCheckoutAsync(h.UserId, job.Id, "127.0.0.1");

        Assert.False(result.Success);
        Assert.Equal(hotjob.Services.Common.ServiceErrorType.Validation, result.ErrorType);
        Assert.Empty(await h.Fixture.Db.Payments.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task FeaturedCallback_JobUnpublishedOrCompanySuspendedAfterCheckout_Refunds()
    {
        await using var h = await CreateHarnessAsync();
        var fake = new ScriptedVnPay(h.VnPay);
        var billing = BillingWith(h.Fixture, fake, h.Clock);

        var draftJob = await SeedJobAsync(h);
        var firstCheckout = await h.Billing.CreateFeaturedCheckoutAsync(h.UserId, draftJob.Id, "127.0.0.1");
        draftJob.Status = JobStatus.Draft;
        await h.Fixture.Db.SaveChangesAsync();
        h.Fixture.Db.ChangeTracker.Clear();

        var first = await billing.ProcessCallbackAsync(Callback(firstCheckout.Data!.TxnRef, 20_000_000));

        Assert.False(first.Granted);
        Assert.Equal(PaymentStatus.Refunded, (await PaymentAsync(h, firstCheckout.Data.TxnRef)).Status);
        Assert.Null((await h.Fixture.Db.JobPostings.AsNoTracking().SingleAsync(j => j.Id == draftJob.Id)).FeaturedUntil);

        var suspendedJob = await SeedJobAsync(h);
        var secondCheckout = await h.Billing.CreateFeaturedCheckoutAsync(h.UserId, suspendedJob.Id, "127.0.0.1");
        var company = await h.Fixture.Db.CompanyProfiles.SingleAsync(c => c.Id == h.Company.Id);
        company.IsActive = false;
        await h.Fixture.Db.SaveChangesAsync();
        h.Fixture.Db.ChangeTracker.Clear();

        var second = await billing.ProcessCallbackAsync(Callback(secondCheckout.Data!.TxnRef, 20_000_000));

        Assert.False(second.Granted);
        Assert.Equal(PaymentStatus.Refunded, (await PaymentAsync(h, secondCheckout.Data.TxnRef)).Status);
        Assert.Null((await h.Fixture.Db.JobPostings.AsNoTracking().SingleAsync(j => j.Id == suspendedJob.Id)).FeaturedUntil);
    }

    [Fact]
    public async Task CandidatePremiumNewCheckout_SupersedesDifferingPending_OldCallbackRefunds()
    {
        await using var h = await CreateHarnessAsync();
        var user = await h.Fixture.SeedUserAsync("candidate@example.com", "Str0ng!Pass1", AppRoles.Candidate);
        var candidate = new Candidate { UserId = user.Id, FullName = "Candidate" };
        h.Fixture.Db.Candidates.Add(candidate);
        await h.Fixture.Db.SaveChangesAsync();
        h.Fixture.Db.ChangeTracker.Clear();

        var first = await h.Billing.CreateCandidatePremiumCheckoutAsync(user.Id, Plan.PremiumMonthlyCode, "127.0.0.1");
        var plan = await h.Fixture.Db.Plans.SingleAsync(p => p.Code == Plan.PremiumMonthlyCode);
        plan.Price = 120_000;
        await h.Fixture.Db.SaveChangesAsync();
        h.Fixture.Db.ChangeTracker.Clear();

        var second = await h.Billing.CreateCandidatePremiumCheckoutAsync(user.Id, Plan.PremiumMonthlyCode, "127.0.0.1");
        Assert.Equal(120_000, second.Data!.Amount);

        var superseded = await PaymentAsync(h, first.Data.TxnRef);
        Assert.Equal(PaymentStatus.Expired, superseded.Status);
        Assert.Equal("Superseded by a newer checkout", superseded.Note);

        var fake = new ScriptedVnPay(h.VnPay);
        var billing = BillingWith(h.Fixture, fake, h.Clock);
        var oldCallback = await billing.ProcessCallbackAsync(Callback(first.Data.TxnRef, 9_900_000));

        Assert.False(oldCallback.Granted);
        Assert.Equal(PaymentStatus.Refunded, (await PaymentAsync(h, first.Data.TxnRef)).Status);
        Assert.Null((await h.Fixture.Db.Candidates.AsNoTracking().SingleAsync(c => c.Id == candidate.Id)).PremiumUntil);

        var newCallback = await billing.ProcessCallbackAsync(Callback(second.Data.TxnRef, 12_000_000));

        Assert.True(newCallback.Granted);
        Assert.Equal(Start.UtcDateTime.AddDays(30),
            (await h.Fixture.Db.Candidates.AsNoTracking().SingleAsync(c => c.Id == candidate.Id)).PremiumUntil);
    }

    [Fact]
    public async Task FeaturedNewCheckoutForDifferentJob_SupersedesOldPending()
    {
        await using var h = await CreateHarnessAsync();
        var firstJob = await SeedJobAsync(h);
        var secondJob = await SeedJobAsync(h);

        var first = await h.Billing.CreateFeaturedCheckoutAsync(h.UserId, firstJob.Id, "127.0.0.1");
        var second = await h.Billing.CreateFeaturedCheckoutAsync(h.UserId, secondJob.Id, "127.0.0.1");

        var superseded = await PaymentAsync(h, first.Data!.TxnRef);
        Assert.Equal(PaymentStatus.Expired, superseded.Status);
        Assert.Equal("Superseded by a newer checkout", superseded.Note);
        Assert.Equal(PaymentStatus.Pending, (await PaymentAsync(h, second.Data!.TxnRef)).Status);

        var fake = new ScriptedVnPay(h.VnPay);
        var billing = BillingWith(h.Fixture, fake, h.Clock);
        var oldCallback = await billing.ProcessCallbackAsync(Callback(first.Data.TxnRef, 20_000_000));

        Assert.False(oldCallback.Granted);
        Assert.Equal(PaymentStatus.Refunded, (await PaymentAsync(h, first.Data.TxnRef)).Status);
        Assert.Null((await h.Fixture.Db.JobPostings.AsNoTracking().SingleAsync(j => j.Id == firstJob.Id)).FeaturedUntil);

        var newCallback = await billing.ProcessCallbackAsync(Callback(second.Data.TxnRef, 20_000_000));

        Assert.True(newCallback.Granted);
        Assert.Equal(Start.UtcDateTime.AddDays(7),
            (await h.Fixture.Db.JobPostings.AsNoTracking().SingleAsync(j => j.Id == secondJob.Id)).FeaturedUntil);
    }

    [Fact]
    public async Task ConcurrentDifferingCheckouts_OnlyOnePendingRemains()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"hj-checkout-{Guid.NewGuid():N}.db");
        var connectionString = $"Data Source={dbPath};Default Timeout=30";
        TestFixture? fx = null;
        try
        {
            fx = await TestFixture.CreateAsync(sqliteConnectionString: connectionString);
            await DatabaseSeeder.SeedAsync(fx.Db, NullLogger.Instance);
            var user = await fx.SeedUserAsync("owner@example.com", "Str0ng!Pass1", AppRoles.Employer);
            var company = new CompanyProfile
            {
                CompanyName = $"Co {Guid.NewGuid():N}",
                Status = CompanyStatus.Approved
            };
            fx.Db.CompanyProfiles.Add(company);
            await fx.Db.SaveChangesAsync();
            fx.Db.Employers.Add(new Employer
            {
                UserId = user.Id,
                CompanyProfileId = company.Id,
                FullName = "Owner",
                IsOwner = true,
                MembershipStatus = MembershipStatus.Active
            });
            await fx.Db.SaveChangesAsync();
            fx.Db.ChangeTracker.Clear();

            var clock = new FakeTimeProvider(Start);
            var vnPay = NewVnPay();
            var billing1 = NewBilling(fx, clock, vnPay);
            var options2 = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connectionString).Options;
            await using var secondContext = new ApplicationDbContext(options2);
            var billing2 = new BillingService(
                secondContext, vnPay,
                Options.Create(new BillingOptions { FeaturedPrice = 200_000, FeaturedDays = 7 }),
                clock, NullLogger<BillingService>.Instance);

            var results = await Task.WhenAll(
                billing1.CreateEmployerPlanCheckoutAsync(user.Id, Plan.StarterCode, "127.0.0.1"),
                billing2.CreateEmployerPlanCheckoutAsync(user.Id, Plan.GrowthCode, "127.0.0.1"));

            Assert.All(results, result => Assert.True(result.Success, string.Join("; ", result.Errors)));
            Assert.NotEqual(results[0].Data!.TxnRef, results[1].Data!.TxnRef);

            var payments = await fx.Db.Payments.AsNoTracking().ToListAsync();
            Assert.Equal(2, payments.Count);
            Assert.Single(payments, payment => payment.Status == PaymentStatus.Pending);
            var loser = Assert.Single(payments, payment => payment.Status == PaymentStatus.Expired);
            Assert.Equal("Superseded by a newer checkout", loser.Note);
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
    public async Task SupersededCallback_StaleContextConflictReload_RefundsInsteadOfGranting()
    {
        await using var h = await CreateHarnessAsync();
        var starterCheckout = await h.Billing.CreateEmployerPlanCheckoutAsync(h.UserId, Plan.StarterCode, "127.0.0.1");

        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(h.Fixture.Connection).Options;
        await using var secondContext = new ApplicationDbContext(options);
        _ = await secondContext.Payments.Include(row => row.Plan)
            .SingleAsync(p => p.VnpTxnRef == starterCheckout.Data!.TxnRef);

        var growthCheckout = await h.Billing.CreateEmployerPlanCheckoutAsync(h.UserId, Plan.GrowthCode, "127.0.0.1");
        Assert.Equal(PaymentStatus.Expired, (await PaymentAsync(h, starterCheckout.Data.TxnRef)).Status);

        var fake = new ScriptedVnPay(h.VnPay);
        var billing2 = new BillingService(
            secondContext, fake,
            Options.Create(new BillingOptions { FeaturedPrice = 200_000, FeaturedDays = 7 }),
            h.Clock, NullLogger<BillingService>.Instance);
        var result = await billing2.ProcessCallbackAsync(Callback(starterCheckout.Data.TxnRef, 50_000_000));

        Assert.False(result.Granted);
        Assert.Equal(PaymentStatus.Refunded, (await PaymentAsync(h, starterCheckout.Data.TxnRef)).Status);
        Assert.Null((await h.Fixture.Db.CompanyProfiles.AsNoTracking()
            .SingleAsync(c => c.Id == h.Company.Id)).PlanId);

        var growthResult = await h.Billing.ProcessCallbackAsync(Callback(growthCheckout.Data!.TxnRef, 150_000_000));

        Assert.True(growthResult.Granted);
        var growth = await h.Fixture.Db.Plans.AsNoTracking().SingleAsync(p => p.Code == Plan.GrowthCode);
        Assert.Equal(growth.Id, (await h.Fixture.Db.CompanyProfiles.AsNoTracking()
            .SingleAsync(c => c.Id == h.Company.Id)).PlanId);
    }

    [Fact]
    public async Task FeaturedPastExpiryDate_RejectedAtCheckoutAndRefundedAtGrant()
    {
        await using var h = await CreateHarnessAsync();
        var pastDueJob = await SeedJobAsync(h);
        pastDueJob.ExpiryDate = Start.UtcDateTime.AddDays(-1);
        await h.Fixture.Db.SaveChangesAsync();
        h.Fixture.Db.ChangeTracker.Clear();

        var rejected = await h.Billing.CreateFeaturedCheckoutAsync(h.UserId, pastDueJob.Id, "127.0.0.1");

        Assert.False(rejected.Success);
        Assert.Equal(hotjob.Services.Common.ServiceErrorType.Validation, rejected.ErrorType);
        Assert.Empty(await h.Fixture.Db.Payments.AsNoTracking().ToListAsync());

        var job = await SeedJobAsync(h);
        var checkout = await h.Billing.CreateFeaturedCheckoutAsync(h.UserId, job.Id, "127.0.0.1");
        Assert.True(checkout.Success, string.Join("; ", checkout.Errors));
        job.ExpiryDate = Start.UtcDateTime.AddDays(-1);
        await h.Fixture.Db.SaveChangesAsync();
        h.Fixture.Db.ChangeTracker.Clear();

        var fake = new ScriptedVnPay(h.VnPay);
        var billing = BillingWith(h.Fixture, fake, h.Clock);
        var result = await billing.ProcessCallbackAsync(Callback(checkout.Data!.TxnRef, 20_000_000));

        Assert.False(result.Granted);
        Assert.Equal(PaymentStatus.Refunded, (await PaymentAsync(h, checkout.Data.TxnRef)).Status);
        Assert.Null((await h.Fixture.Db.JobPostings.AsNoTracking().SingleAsync(j => j.Id == job.Id)).FeaturedUntil);
    }

    [Fact]
    public async Task SystemRefund_ConcurrentReplayDuringClaimedGatewayCall_DoesNotCallGatewayTwice()
    {
        await using var h = await CreateHarnessAsync();
        var job = await SeedJobAsync(h);
        var checkout = await h.Billing.CreateFeaturedCheckoutAsync(h.UserId, job.Id, "127.0.0.1");
        h.Fixture.Db.JobPostings.Remove(job);
        await h.Fixture.Db.SaveChangesAsync();
        h.Fixture.Db.ChangeTracker.Clear();

        var entered = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var fake = new ScriptedVnPay(h.VnPay)
        {
            OnRefundAsync = async () =>
            {
                entered.TrySetResult();
                await release.Task;
            }
        };
        var billing = BillingWith(h.Fixture, fake, h.Clock);
        var winnerTask = billing.ProcessCallbackAsync(Callback(checkout.Data!.TxnRef, 20_000_000));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));

            // A replay on a fresh context loads Refunding with the claimer's lease held.
            var options = new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseSqlite(h.Fixture.Connection).Options;
            await using var loserContext = new ApplicationDbContext(options);
            var loserFake = new ScriptedVnPay(h.VnPay);
            var loser = new BillingService(
                loserContext, loserFake,
                Options.Create(new BillingOptions { FeaturedPrice = 200_000, FeaturedDays = 7 }),
                h.Clock, NullLogger<BillingService>.Instance);
            var loserResult = await loser.ProcessCallbackAsync(Callback(checkout.Data.TxnRef, 20_000_000));

            Assert.Equal("97", loserResult.RspCode);
            Assert.False(loserResult.Granted);
            Assert.Empty(loserFake.RefundRequestIds);
            Assert.Single(fake.RefundRequestIds);
        }
        finally
        {
            release.TrySetResult();
        }

        var winnerResult = await winnerTask;

        Assert.Equal("00", winnerResult.RspCode);
        Assert.Equal(PaymentStatus.Refunded, (await PaymentAsync(h, checkout.Data.TxnRef)).Status);
        Assert.Single(fake.RefundRequestIds);
    }

    [Fact]
    public async Task CreateCheckout_WhenSupersededRowFlipsMidTransaction_RetriesAndSucceeds()
    {
        await using var h = await CreateHarnessAsync();
        var growthCheckout = await h.Billing.CreateEmployerPlanCheckoutAsync(h.UserId, Plan.GrowthCode, "127.0.0.1");
        var growthPaymentId = (await PaymentAsync(h, growthCheckout.Data!.TxnRef)).Id;

        var failed = await h.Billing.ProcessCallbackAsync(
            Callback(growthCheckout.Data.TxnRef, 150_000_000, responseCode: "24", transactionStatus: "02"));
        Assert.False(failed.Granted);

        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(h.Fixture.Connection).Options;
        await using var secondContext = new ApplicationDbContext(options);
        _ = await secondContext.Payments.SingleAsync(p => p.Id == growthPaymentId);

        // Simulate the concurrent flip: the row is Pending again in the database while the second
        // context's tracked original Status says Failed, so its supersede save hits the Status
        // token and the checkout transaction must retry with fresh reads instead of aborting.
        await h.Fixture.Db.Payments
            .Where(p => p.Id == growthPaymentId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(p => p.Status, PaymentStatus.Pending));
        h.Fixture.Db.ChangeTracker.Clear();

        var secondBilling = new BillingService(
            secondContext, h.VnPay,
            Options.Create(new BillingOptions { FeaturedPrice = 200_000, FeaturedDays = 7 }),
            h.Clock, NullLogger<BillingService>.Instance);
        var starter = await secondBilling.CreateEmployerPlanCheckoutAsync(h.UserId, Plan.StarterCode, "127.0.0.1");

        Assert.True(starter.Success, string.Join("; ", starter.Errors));
        var growth = await PaymentAsync(h, growthCheckout.Data.TxnRef);
        Assert.Equal(PaymentStatus.Expired, growth.Status);
        Assert.Equal("Superseded by a newer checkout", growth.Note);
        Assert.Equal(PaymentStatus.Pending, (await PaymentAsync(h, starter.Data!.TxnRef)).Status);
    }

    // Returns the start time on the first call (callback entry), then jumps the inner clock:
    // models a longer-than-lease stall between callback entry and the refund claim.
    private sealed class SteppingTimeProvider(FakeTimeProvider inner) : TimeProvider
    {
        private bool _jumped;

        public override DateTimeOffset GetUtcNow()
        {
            var now = inner.GetUtcNow();
            if (!_jumped)
            {
                _jumped = true;
                inner.Advance(TimeSpan.FromMinutes(3));
            }

            return now;
        }
    }

    [Fact]
    public async Task SystemRefundClaim_LeaseExpiryComputedFromClaimTimeNotCallbackEntry()
    {
        await using var h = await CreateHarnessAsync();
        var job = await SeedJobAsync(h);
        var checkout = await h.Billing.CreateFeaturedCheckoutAsync(h.UserId, job.Id, "127.0.0.1");
        h.Fixture.Db.JobPostings.Remove(job);
        await h.Fixture.Db.SaveChangesAsync();
        h.Fixture.Db.ChangeTracker.Clear();

        DateTime? leaseAtGatewayCall = null;
        var fake = new ScriptedVnPay(h.VnPay)
        {
            OnRefundAsync = async () =>
            {
                leaseAtGatewayCall = await h.Fixture.Db.Payments.AsNoTracking()
                    .Where(p => p.Id == checkout.Data!.PaymentId)
                    .Select(p => p.RefundLeaseExpiresAt)
                    .FirstAsync();
            }
        };
        var billing = new BillingService(
            h.Fixture.Db, fake,
            Options.Create(new BillingOptions { FeaturedPrice = 200_000, FeaturedDays = 7 }),
            new SteppingTimeProvider(h.Clock), NullLogger<BillingService>.Instance);
        var result = await billing.ProcessCallbackAsync(Callback(checkout.Data.TxnRef, 20_000_000));

        Assert.Equal("00", result.RspCode);
        // Callback entry was Start; the claim happened after the simulated 3-minute stall,
        // so the lease must expire 2 minutes after the claim (Start + 5m), not Start + 2m.
        Assert.Equal(Start.UtcDateTime.AddMinutes(5), leaseAtGatewayCall);
    }

    [Fact]
    public async Task ContinuingPeriodGrant_DoesNotOverwriteConcurrentStartEdit()
    {
        await using var h = await CreateHarnessAsync();
        var starter = await h.Fixture.Db.Plans.AsNoTracking().SingleAsync(p => p.Code == Plan.StarterCode);
        h.Company.PlanId = starter.Id;
        h.Company.PlanStartedAt = Start.UtcDateTime.AddDays(-30);
        h.Company.PlanExpiresAt = Start.UtcDateTime.AddDays(30);
        h.Fixture.Db.Payments.Add(new Payment
        {
            PayerUserId = h.UserId,
            CompanyProfileId = h.Company.Id,
            PlanId = starter.Id,
            Purpose = PaymentPurpose.EmployerPlan,
            Amount = 500_000,
            DurationDaysSnapshot = starter.DurationDays,
            Status = PaymentStatus.Pending,
            CreatedAt = Start.UtcDateTime,
            VnpTxnRef = "HJSTART00001"
        });
        await h.Fixture.Db.SaveChangesAsync();

        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(h.Fixture.Connection).Options;
        await using var secondContext = new ApplicationDbContext(options);
        _ = await secondContext.CompanyProfiles.SingleAsync(c => c.Id == h.Company.Id);

        var concurrentStart = Start.UtcDateTime.AddDays(-10);
        h.Company.PlanStartedAt = concurrentStart;
        await h.Fixture.Db.SaveChangesAsync();

        var secondBilling = new BillingService(
            secondContext, h.VnPay,
            Options.Create(new BillingOptions { FeaturedPrice = 200_000, FeaturedDays = 7 }),
            h.Clock, NullLogger<BillingService>.Instance);
        var result = await secondBilling.ProcessCallbackAsync(Callback("HJSTART00001", 50_000_000));

        Assert.True(result.Granted);
        var company = await h.Fixture.Db.CompanyProfiles.AsNoTracking()
            .SingleAsync(c => c.Id == h.Company.Id);
        Assert.Equal(concurrentStart, company.PlanStartedAt);
        Assert.Equal(Start.UtcDateTime.AddDays(60), company.PlanExpiresAt);
    }
}
