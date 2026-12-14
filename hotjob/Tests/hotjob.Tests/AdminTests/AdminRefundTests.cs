using hotjob.Data;
using hotjob.Models.Admin;
using hotjob.Models.Billing;
using hotjob.Models.Users;
using hotjob.Services.Admin;
using hotjob.Services.Billing;
using hotjob.Services.Common;
using hotjob.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace hotjob.Tests.AdminTests;

/// <summary>Admin full refunds through VNPay: gateway outcome, status change and taking back purchased time.</summary>
public sealed class AdminRefundTests
{
    private const string AdminEmail = "refunds@example.com";
    private static readonly DateTimeOffset Now = new(2026, 11, 29, 8, 0, 0, TimeSpan.Zero);
    private static DateTime NowUtc => Now.UtcDateTime;

    /// <summary>Records each refund request and answers with a scripted result.</summary>
    private sealed class FakeVnPay : IVnPayService
    {
        public List<(string TxnRef, string CreatedBy)> Calls { get; } = [];
        public List<string?> RefundRequestIds { get; } = [];
        public List<decimal?> RefundAmounts { get; } = [];
        public TaskCompletionSource? Gate { get; set; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public VnPayRefundResult Result { get; set; } = new(true, "00", "Success", "14700001", "05");
        public Exception? Throw { get; set; }
        public bool IsConfigured { get; set; } = true;

        public string CreatePaymentUrl(Payment payment, string clientIp, DateTimeOffset now) => throw new NotSupportedException();

        public VnPayCallbackResult ValidateCallback(IReadOnlyDictionary<string, string?> query) => throw new NotSupportedException();

        public async Task<VnPayRefundResult> RefundAsync(Payment payment, string createdBy, DateTimeOffset now, CancellationToken cancellationToken = default)
        {
            Calls.Add((payment.VnpTxnRef, createdBy));
            RefundRequestIds.Add(payment.VnpRefundRequestId);
            RefundAmounts.Add(payment.RefundAmount);
            Entered.TrySetResult();
            if (Gate is not null)
            {
                await Gate.Task;
            }

            return Throw is null ? Result : throw Throw;
        }
    }

    private sealed record Harness(TestFixture Fx, FakeVnPay VnPay, AdminBillingService Service, string AdminId) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Fx.DisposeAsync();
    }

    private static async Task<Harness> CreateAsync()
    {
        var fx = await TestFixture.CreateAsync();
        await DatabaseSeeder.SeedAsync(fx.Db, NullLogger.Instance);
        var admin = await fx.SeedUserAsync(AdminEmail, role: AppRoles.Admin);
        fx.SignInAdminOnCircuit(admin.Id, AdminEmail);
        var vnPay = new FakeVnPay();
        var service = new AdminBillingService(
            fx.Db,
            fx.CreateAuditService(),
            Options.Create(new BillingOptions { FeaturedDays = 7 }),
            vnPay,
            NullLogger<AdminBillingService>.Instance,
            new FakeTimeProvider(Now));
        return new Harness(fx, vnPay, service, admin.Id);
    }

    private static Task<Plan> PlanAsync(TestFixture fx, string code) =>
        fx.Db.Plans.AsNoTracking().SingleAsync(plan => plan.Code == code);

    private static async Task<Payment> AddPaidAsync(TestFixture fx, Payment payment)
    {
        payment.Status = PaymentStatus.Paid;
        payment.CreatedAt = NowUtc.AddDays(-3);
        payment.PaidAt = NowUtc.AddDays(-3);
        payment.VnpTransactionNo ??= "14600001";
        payment.VnpResponseCode = "00";
        fx.Db.Payments.Add(payment);
        await fx.Db.SaveChangesAsync();
        fx.Db.ChangeTracker.Clear();
        return payment;
    }

    private static async Task<(CompanyProfile Company, string OwnerId)> CompanyOnPlanAsync(TestFixture fx, Plan plan, DateTime expiresAt)
    {
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var owner = await MatchTestData.CreateEmployerAsync(fx, company.Id, $"owner{Guid.NewGuid():N}@acme.test");
        company.PlanId = plan.Id;
        company.PlanStartedAt = NowUtc.AddDays(-3);
        company.PlanExpiresAt = expiresAt;
        await fx.Db.SaveChangesAsync();
        return (company, owner.UserId);
    }

    [Fact]
    public async Task Refund_EmployerPlan_MarksRefunded_TakesBackOnePeriod_AndAudits()
    {
        await using var h = await CreateAsync();
        var fx = h.Fx;
        var starter = await PlanAsync(fx, Plan.StarterCode);
        // Two stacked purchases: 57 days left. Refunding one removes exactly one period.
        var (company, ownerId) = await CompanyOnPlanAsync(fx, starter, NowUtc.AddDays(27 + starter.DurationDays));
        var payment = await AddPaidAsync(fx, new Payment
        {
            PayerUserId = ownerId, CompanyProfileId = company.Id, PlanId = starter.Id,
            Purpose = PaymentPurpose.EmployerPlan, Amount = 500_000, VnpTxnRef = "HJREFUND0001"
        });

        var result = await h.Service.RefundPaymentAsync(payment.Id, "  Customer asked within 7 days ");

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal(NowUtc.AddDays(27), result.Data!.EntitlementExpiresAt);
        Assert.Equal("14700001", result.Data.VnpRefundTransactionNo);
        Assert.Equal([("HJREFUND0001", h.AdminId)], h.VnPay.Calls);
        Assert.Equal(500_000m, Assert.Single(h.VnPay.RefundAmounts));

        var stored = await fx.Db.Payments.AsNoTracking().SingleAsync(p => p.Id == payment.Id);
        Assert.Equal(PaymentStatus.Refunded, stored.Status);
        Assert.Equal(NowUtc, stored.RefundedAt);
        Assert.Equal("14700001", stored.VnpRefundTransactionNo);
        Assert.Equal(NowUtc.AddDays(27), (await fx.Db.CompanyProfiles.AsNoTracking().SingleAsync(c => c.Id == company.Id)).PlanExpiresAt);

        var log = await fx.Db.AdminAuditLogs.AsNoTracking().SingleAsync();
        Assert.Equal((AuditActions.BillingRefund, AuditTargetTypes.Payment, payment.Id.ToString()), (log.Action, log.TargetType, log.TargetId));
        Assert.Contains("Customer asked within 7 days", log.Detail);
        Assert.Contains("HJREFUND0001", log.Detail);
    }

    [Fact]
    public async Task Refund_EmployerPlan_ProratesUnusedTime()
    {
        await using var h = await CreateAsync();
        var fx = h.Fx;
        var starter = await PlanAsync(fx, Plan.StarterCode);
        var (company, ownerId) = await CompanyOnPlanAsync(fx, starter, NowUtc.AddDays(5));
        var payment = await AddPaidAsync(fx, new Payment
        {
            PayerUserId = ownerId, CompanyProfileId = company.Id, PlanId = starter.Id,
            Purpose = PaymentPurpose.EmployerPlan, Amount = 500_000, VnpTxnRef = "HJREFUNDPRORATE"
        });

        var result = await h.Service.RefundPaymentAsync(payment.Id, "Prorated refund");

        Assert.True(result.Success, string.Join("; ", result.Errors));
        // Five of thirty days remain unused: 500,000 * 5/30 = 83,333 VND.
        Assert.Equal(83_333m, Assert.Single(h.VnPay.RefundAmounts));
        Assert.Equal(NowUtc, (await fx.Db.CompanyProfiles.AsNoTracking().SingleAsync(c => c.Id == company.Id)).PlanExpiresAt);
    }

    [Fact]
    public async Task Refund_WhenLessThanOnePeriodRemains_EndsThePlanNow()
    {
        await using var h = await CreateAsync();
        var fx = h.Fx;
        var starter = await PlanAsync(fx, Plan.StarterCode);
        var (company, ownerId) = await CompanyOnPlanAsync(fx, starter, NowUtc.AddDays(5));
        var payment = await AddPaidAsync(fx, new Payment
        {
            PayerUserId = ownerId, CompanyProfileId = company.Id, PlanId = starter.Id,
            Purpose = PaymentPurpose.EmployerPlan, Amount = 500_000, VnpTxnRef = "HJREFUND0002"
        });

        var result = await h.Service.RefundPaymentAsync(payment.Id, "Duplicate charge");

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal(NowUtc, (await fx.Db.CompanyProfiles.AsNoTracking().SingleAsync(c => c.Id == company.Id)).PlanExpiresAt);
    }

    [Fact]
    public async Task Refund_AfterCompanySwitchedPlan_LeavesTheNewPlanAlone()
    {
        await using var h = await CreateAsync();
        var fx = h.Fx;
        var starter = await PlanAsync(fx, Plan.StarterCode);
        var growth = await PlanAsync(fx, Plan.GrowthCode);
        var (company, ownerId) = await CompanyOnPlanAsync(fx, growth, NowUtc.AddDays(30));
        var payment = await AddPaidAsync(fx, new Payment
        {
            PayerUserId = ownerId, CompanyProfileId = company.Id, PlanId = starter.Id,
            Purpose = PaymentPurpose.EmployerPlan, Amount = 500_000, VnpTxnRef = "HJREFUND0003"
        });

        Assert.True((await h.Service.RefundPaymentAsync(payment.Id, "Old purchase")).Success);

        var reloaded = await fx.Db.CompanyProfiles.AsNoTracking().SingleAsync(c => c.Id == company.Id);
        Assert.Equal((growth.Id, NowUtc.AddDays(30)), (reloaded.PlanId!.Value, reloaded.PlanExpiresAt!.Value));
    }

    [Fact]
    public async Task Refund_Featured_RemovesTheFeaturedDays()
    {
        await using var h = await CreateAsync();
        var fx = h.Fx;
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var owner = await MatchTestData.CreateEmployerAsync(fx, company.Id, "owner@acme.test");
        var job = await MatchTestData.CreateJobAsync(fx, company.Id, [], title: "Backend");
        job.FeaturedUntil = NowUtc.AddDays(10);
        await fx.Db.SaveChangesAsync();
        var payment = await AddPaidAsync(fx, new Payment
        {
            PayerUserId = owner.UserId, CompanyProfileId = company.Id, JobPostingId = job.Id,
            Purpose = PaymentPurpose.EmployerFeatured, Amount = 200_000, VnpTxnRef = "HJREFUND0004"
        });

        var result = await h.Service.RefundPaymentAsync(payment.Id, "Featured by mistake");

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal(NowUtc.AddDays(3), (await fx.Db.JobPostings.AsNoTracking().SingleAsync(j => j.Id == job.Id)).FeaturedUntil);
    }

    [Fact]
    public async Task Refund_CandidatePremium_ShortensPremiumAndBoost()
    {
        await using var h = await CreateAsync();
        var fx = h.Fx;
        var premium = await PlanAsync(fx, Plan.PremiumMonthlyCode);
        var (candidate, _) = await MatchTestData.CreateCandidateAsync(fx, "cand@example.com");
        candidate.PremiumPlanId = premium.Id;
        candidate.PremiumUntil = NowUtc.AddDays(premium.DurationDays + 4);
        candidate.BoostUntil = candidate.PremiumUntil;
        await fx.Db.SaveChangesAsync();
        var payment = await AddPaidAsync(fx, new Payment
        {
            PayerUserId = candidate.UserId, CandidateId = candidate.Id, PlanId = premium.Id,
            Purpose = PaymentPurpose.CandidatePremium, Amount = 99_000, VnpTxnRef = "HJREFUND0005"
        });

        Assert.True((await h.Service.RefundPaymentAsync(payment.Id, "Not satisfied")).Success);

        var reloaded = await fx.Db.Candidates.AsNoTracking().SingleAsync(c => c.Id == candidate.Id);
        Assert.Equal((NowUtc.AddDays(4), NowUtc.AddDays(4)), (reloaded.PremiumUntil!.Value, reloaded.BoostUntil!.Value));
    }

    [Theory]
    [InlineData("94", true, "already being processed", PaymentStatus.Paid)]
    [InlineData("97", true, "checksum", PaymentStatus.Paid)]
    [InlineData("00", false, "signature did not verify", PaymentStatus.Refunding)]
    public async Task Refund_GatewayRefusalOrUnverifiedAnswer_ChangesNothing(
        string code, bool validSignature, string message, PaymentStatus expectedStatus)
    {
        await using var h = await CreateAsync();
        var fx = h.Fx;
        var starter = await PlanAsync(fx, Plan.StarterCode);
        var (company, ownerId) = await CompanyOnPlanAsync(fx, starter, NowUtc.AddDays(20));
        var payment = await AddPaidAsync(fx, new Payment
        {
            PayerUserId = ownerId, CompanyProfileId = company.Id, PlanId = starter.Id,
            Purpose = PaymentPurpose.EmployerPlan, Amount = 500_000, VnpTxnRef = "HJREFUND0006"
        });
        h.VnPay.Result = new VnPayRefundResult(validSignature, code, "msg", null, null);

        var result = await h.Service.RefundPaymentAsync(payment.Id, "Try");

        Assert.Equal(ServiceErrorType.Conflict, result.ErrorType);
        Assert.Contains(message, result.Errors.Single());
        fx.Db.ChangeTracker.Clear();
        var stored = await fx.Db.Payments.AsNoTracking().SingleAsync(p => p.Id == payment.Id);
        Assert.Equal(expectedStatus, stored.Status);
        Assert.Null(stored.RefundedAt);
        Assert.Equal(NowUtc.AddDays(20),
            (await fx.Db.CompanyProfiles.AsNoTracking().SingleAsync(c => c.Id == company.Id)).PlanExpiresAt);
        Assert.Empty(await fx.Db.AdminAuditLogs.ToListAsync());
    }

    [Fact]
    public async Task Refund_WhenVnPayIsUnreachable_ChangesNothing()
    {
        await using var h = await CreateAsync();
        var fx = h.Fx;
        var starter = await PlanAsync(fx, Plan.StarterCode);
        var (company, ownerId) = await CompanyOnPlanAsync(fx, starter, NowUtc.AddDays(20));
        var payment = await AddPaidAsync(fx, new Payment
        {
            PayerUserId = ownerId, CompanyProfileId = company.Id, PlanId = starter.Id,
            Purpose = PaymentPurpose.EmployerPlan, Amount = 500_000, VnpTxnRef = "HJREFUND0007"
        });
        h.VnPay.Throw = new HttpRequestException("connection refused");

        var result = await h.Service.RefundPaymentAsync(payment.Id, "Try");

        Assert.Equal(ServiceErrorType.Conflict, result.ErrorType);
        Assert.Contains("could not be reached", result.Errors.Single());
        fx.Db.ChangeTracker.Clear();
        var stored = await fx.Db.Payments.AsNoTracking().SingleAsync(p => p.Id == payment.Id);
        Assert.Equal(PaymentStatus.Refunding, stored.Status);
        Assert.Null(stored.RefundedAt);
        Assert.Equal(NowUtc.AddDays(20),
            (await fx.Db.CompanyProfiles.AsNoTracking().SingleAsync(c => c.Id == company.Id)).PlanExpiresAt);
        Assert.Empty(await fx.Db.AdminAuditLogs.ToListAsync());
    }

    [Fact]
    public async Task Refund_WhenVnPayAnswersWithHttpError_ChangesNothing()
    {
        await using var h = await CreateAsync();
        var fx = h.Fx;
        var starter = await PlanAsync(fx, Plan.StarterCode);
        var (company, ownerId) = await CompanyOnPlanAsync(fx, starter, NowUtc.AddDays(20));
        var payment = await AddPaidAsync(fx, new Payment
        {
            PayerUserId = ownerId, CompanyProfileId = company.Id, PlanId = starter.Id,
            Purpose = PaymentPurpose.EmployerPlan, Amount = 500_000, VnpTxnRef = "HJREFUND0008"
        });
        h.VnPay.Throw = new HttpRequestException("boom", null, System.Net.HttpStatusCode.InternalServerError);

        var result = await h.Service.RefundPaymentAsync(payment.Id, "Try");

        Assert.Equal(ServiceErrorType.Conflict, result.ErrorType);
        Assert.Contains("HTTP 500", result.Errors.Single());
        fx.Db.ChangeTracker.Clear();
        var stored = await fx.Db.Payments.AsNoTracking().SingleAsync(p => p.Id == payment.Id);
        Assert.Equal(PaymentStatus.Refunding, stored.Status);
        Assert.Null(stored.RefundedAt);
        Assert.Equal(NowUtc.AddDays(20),
            (await fx.Db.CompanyProfiles.AsNoTracking().SingleAsync(c => c.Id == company.Id)).PlanExpiresAt);
        Assert.Empty(await fx.Db.AdminAuditLogs.ToListAsync());
    }

    [Fact]
    public async Task Refund_RejectsIneligiblePaymentsWithoutCallingVnPay()
    {
        await using var h = await CreateAsync();
        var fx = h.Fx;
        var starter = await PlanAsync(fx, Plan.StarterCode);
        var (company, ownerId) = await CompanyOnPlanAsync(fx, starter, NowUtc.AddDays(20));
        Payment Make(string txnRef, PaymentStatus status, decimal amount = 500_000, string? transactionNo = "14600009") => new()
        {
            PayerUserId = ownerId, CompanyProfileId = company.Id, PlanId = starter.Id, Purpose = PaymentPurpose.EmployerPlan,
            Amount = amount, Status = status, CreatedAt = NowUtc.AddDays(-1), VnpTxnRef = txnRef, VnpTransactionNo = transactionNo
        };
        var pending = Make("HJPENDING01", PaymentStatus.Pending);
        var failed = Make("HJFAILED001", PaymentStatus.Failed);
        var refunded = Make("HJREFUNDED1", PaymentStatus.Refunded);
        var manual = Make("MANUAL-2611290800abc", PaymentStatus.Paid, amount: 0, transactionNo: null);
        var noTransaction = Make("HJNOTXN0001", PaymentStatus.Paid, transactionNo: null);
        fx.Db.Payments.AddRange(pending, failed, refunded, manual, noTransaction);
        await fx.Db.SaveChangesAsync();
        fx.Db.ChangeTracker.Clear();

        Assert.Equal(ServiceErrorType.Validation, (await h.Service.RefundPaymentAsync(failed.Id, "  ")).ErrorType);
        Assert.Equal(ServiceErrorType.NotFound, (await h.Service.RefundPaymentAsync(9999, "x")).ErrorType);
        foreach (var payment in new[] { pending, failed, refunded, manual, noTransaction })
        {
            Assert.Equal(ServiceErrorType.Conflict, (await h.Service.RefundPaymentAsync(payment.Id, "x")).ErrorType);
        }

        h.VnPay.IsConfigured = false;
        var paid = await AddPaidAsync(fx, Make("HJPAID00001", PaymentStatus.Paid));
        Assert.Contains("not configured", (await h.Service.RefundPaymentAsync(paid.Id, "x")).Errors.Single());

        Assert.Empty(h.VnPay.Calls);
        Assert.Empty(await fx.Db.AdminAuditLogs.ToListAsync());
    }

    [Fact]
    public async Task Refund_RequiresAnAdmin()
    {
        await using var h = await CreateAsync();
        h.Fx.AuthStateProvider.SignIn(new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity()));

        await Assert.ThrowsAsync<InvalidOperationException>(() => h.Service.RefundPaymentAsync(1, "x"));
        Assert.Empty(h.VnPay.Calls);
    }

    [Fact]
    public async Task ListPayments_OffersRefundOnlyForRealPaidPurchases()
    {
        await using var h = await CreateAsync();
        var fx = h.Fx;
        var starter = await PlanAsync(fx, Plan.StarterCode);
        var (company, ownerId) = await CompanyOnPlanAsync(fx, starter, NowUtc.AddDays(20));
        var payment = await AddPaidAsync(fx, new Payment
        {
            PayerUserId = ownerId, CompanyProfileId = company.Id, PlanId = starter.Id,
            Purpose = PaymentPurpose.EmployerPlan, Amount = 500_000, VnpTxnRef = "HJREFUND0010"
        });
        Assert.True((await h.Service.GrantCompanyPlanAsync(company.Id, Plan.StarterCode, "Promo")).Success);

        var before = (await h.Service.ListPaymentsAsync(new())).Data!.Items;
        Assert.Equal([true, false], before.OrderBy(p => p.IsManualGrant).Select(p => p.CanRefund).ToArray());

        Assert.True((await h.Service.RefundPaymentAsync(payment.Id, "Refund")).Success);
        var after = (await h.Service.ListPaymentsAsync(new())).Data!.Items.Single(p => p.Id == payment.Id);
        Assert.Equal((nameof(PaymentStatus.Refunded), false, NowUtc), (after.Status, after.CanRefund, after.RefundedAt!.Value));
    }


    [Fact]
    public async Task ConcurrentRefund_StaleSecondCallerLosesWithoutCallingGateway()
    {
        await using var h = await CreateAsync();
        var fx = h.Fx;
        var starter = await PlanAsync(fx, Plan.StarterCode);
        var (company, ownerId) = await CompanyOnPlanAsync(fx, starter, NowUtc.AddDays(27 + starter.DurationDays));
        var payment = await AddPaidAsync(fx, new Payment
        {
            PayerUserId = ownerId, CompanyProfileId = company.Id, PlanId = starter.Id,
            Purpose = PaymentPurpose.EmployerPlan, Amount = 500_000, VnpTxnRef = "HJREFUND0020"
        });

        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(fx.Connection).Options;
        await using var secondContext = new ApplicationDbContext(options);
        _ = await secondContext.Payments.Include(row => row.Plan)
            .SingleAsync(row => row.Id == payment.Id);
        var secondService = new AdminBillingService(
            secondContext,
            new AdminAuditService(secondContext, fx.HttpContextAccessor, fx.AuthStateProvider),
            Options.Create(new BillingOptions { FeaturedDays = 7 }),
            h.VnPay,
            NullLogger<AdminBillingService>.Instance,
            new FakeTimeProvider(Now));

        Assert.True((await h.Service.RefundPaymentAsync(payment.Id, "First")).Success);
        var second = await secondService.RefundPaymentAsync(payment.Id, "Second");

        Assert.Equal(ServiceErrorType.Conflict, second.ErrorType);
        Assert.Single(h.VnPay.Calls);
        Assert.Equal(PaymentStatus.Refunded,
            (await fx.Db.Payments.AsNoTracking().SingleAsync(p => p.Id == payment.Id)).Status);
    }

    [Fact]
    public async Task Refund_RetryAfterRefusal_ReusesPersistedRequestId()
    {
        await using var h = await CreateAsync();
        var fx = h.Fx;
        var starter = await PlanAsync(fx, Plan.StarterCode);
        var (company, ownerId) = await CompanyOnPlanAsync(fx, starter, NowUtc.AddDays(20));
        var payment = await AddPaidAsync(fx, new Payment
        {
            PayerUserId = ownerId, CompanyProfileId = company.Id, PlanId = starter.Id,
            Purpose = PaymentPurpose.EmployerPlan, Amount = 500_000, VnpTxnRef = "HJREFUND0021"
        });
        h.VnPay.Result = new VnPayRefundResult(true, "94", "duplicate", null, null);
        Assert.False((await h.Service.RefundPaymentAsync(payment.Id, "First")).Success);

        h.VnPay.Result = new VnPayRefundResult(true, "00", "Success", "14700001", "05");
        Assert.True((await h.Service.RefundPaymentAsync(payment.Id, "Retry")).Success);

        Assert.Equal(2, h.VnPay.RefundRequestIds.Count);
        Assert.False(string.IsNullOrWhiteSpace(h.VnPay.RefundRequestIds[0]));
        Assert.Equal(h.VnPay.RefundRequestIds[0], h.VnPay.RefundRequestIds[1]);
    }

    [Fact]
    public async Task Refund_AfterPlanDurationEdited_RemovesOnlyPurchasedPeriod()
    {
        await using var h = await CreateAsync();
        var fx = h.Fx;
        var starter = await PlanAsync(fx, Plan.StarterCode);
        var purchasedDays = starter.DurationDays;
        var (company, ownerId) = await CompanyOnPlanAsync(fx, starter, NowUtc.AddDays(purchasedDays * 2));
        var payment = await AddPaidAsync(fx, new Payment
        {
            PayerUserId = ownerId, CompanyProfileId = company.Id, PlanId = starter.Id,
            Purpose = PaymentPurpose.EmployerPlan, Amount = 500_000, VnpTxnRef = "HJREFUND0022",
            DurationDaysSnapshot = purchasedDays
        });
        var plan = await fx.Db.Plans.SingleAsync(p => p.Id == starter.Id);
        plan.DurationDays = purchasedDays * 2;
        await fx.Db.SaveChangesAsync();
        fx.Db.ChangeTracker.Clear();

        Assert.True((await h.Service.RefundPaymentAsync(payment.Id, "Refund first")).Success);

        var reloaded = await fx.Db.CompanyProfiles.AsNoTracking().SingleAsync(c => c.Id == company.Id);
        Assert.Equal(NowUtc.AddDays(purchasedDays), reloaded.PlanExpiresAt);
    }


    [Fact]
    public async Task Refund_ResumeAfterCrashAfterClaim_UsesPersistedRequestId()
    {
        await using var h = await CreateAsync();
        var fx = h.Fx;
        var starter = await PlanAsync(fx, Plan.StarterCode);
        var (company, ownerId) = await CompanyOnPlanAsync(fx, starter, NowUtc.AddDays(27 + starter.DurationDays));
        var payment = await AddPaidAsync(fx, new Payment
        {
            PayerUserId = ownerId, CompanyProfileId = company.Id, PlanId = starter.Id,
            Purpose = PaymentPurpose.EmployerPlan, Amount = 500_000, VnpTxnRef = "HJREFUND0030",
            VnpRefundRequestId = "0123456789abcdef0123456789abcdef",
            DurationDaysSnapshot = starter.DurationDays
        });
        var claimed = await fx.Db.Payments.SingleAsync(p => p.Id == payment.Id);
        claimed.Status = PaymentStatus.Refunding;
        await fx.Db.SaveChangesAsync();
        fx.Db.ChangeTracker.Clear();

        var listed = (await h.Service.ListPaymentsAsync(new())).Data!.Items.Single();
        Assert.False(listed.CanRefund);
        Assert.True(listed.CanResumeRefund);

        var result = await h.Service.RefundPaymentAsync(payment.Id, "Resume after crash");

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal(["0123456789abcdef0123456789abcdef"], h.VnPay.RefundRequestIds);
        Assert.Equal(PaymentStatus.Refunded,
            (await fx.Db.Payments.AsNoTracking().SingleAsync(p => p.Id == payment.Id)).Status);
        Assert.Equal(NowUtc.AddDays(27),
            (await fx.Db.CompanyProfiles.AsNoTracking().SingleAsync(c => c.Id == company.Id)).PlanExpiresAt);
        Assert.Single(await fx.Db.AdminAuditLogs.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task Refund_TimeoutThenResume_RefundsOnceWithSameRequestId()
    {
        await using var h = await CreateAsync();
        var fx = h.Fx;
        var starter = await PlanAsync(fx, Plan.StarterCode);
        var (company, ownerId) = await CompanyOnPlanAsync(fx, starter, NowUtc.AddDays(27 + starter.DurationDays));
        var payment = await AddPaidAsync(fx, new Payment
        {
            PayerUserId = ownerId, CompanyProfileId = company.Id, PlanId = starter.Id,
            Purpose = PaymentPurpose.EmployerPlan, Amount = 500_000, VnpTxnRef = "HJREFUND0031",
            DurationDaysSnapshot = starter.DurationDays
        });
        h.VnPay.Throw = new HttpRequestException("connection reset");

        var first = await h.Service.RefundPaymentAsync(payment.Id, "First try");

        Assert.Equal(ServiceErrorType.Conflict, first.ErrorType);
        fx.Db.ChangeTracker.Clear();
        var stuck = await fx.Db.Payments.AsNoTracking().SingleAsync(p => p.Id == payment.Id);
        Assert.Equal(PaymentStatus.Refunding, stuck.Status);
        Assert.False(string.IsNullOrWhiteSpace(stuck.VnpRefundRequestId));
        Assert.Equal(NowUtc.AddDays(27 + starter.DurationDays),
            (await fx.Db.CompanyProfiles.AsNoTracking().SingleAsync(c => c.Id == company.Id)).PlanExpiresAt);
        Assert.Empty(await fx.Db.AdminAuditLogs.AsNoTracking().ToListAsync());

        h.VnPay.Throw = null;
        var second = await h.Service.RefundPaymentAsync(payment.Id, "Resume after timeout");

        Assert.True(second.Success, string.Join("; ", second.Errors));
        Assert.Equal(2, h.VnPay.RefundRequestIds.Count);
        Assert.False(string.IsNullOrWhiteSpace(h.VnPay.RefundRequestIds[0]));
        Assert.Equal(h.VnPay.RefundRequestIds[0], h.VnPay.RefundRequestIds[1]);
        Assert.Equal(PaymentStatus.Refunded,
            (await fx.Db.Payments.AsNoTracking().SingleAsync(p => p.Id == payment.Id)).Status);
        Assert.Equal(NowUtc.AddDays(27),
            (await fx.Db.CompanyProfiles.AsNoTracking().SingleAsync(c => c.Id == company.Id)).PlanExpiresAt);
        Assert.Single(await fx.Db.AdminAuditLogs.AsNoTracking().ToListAsync());
    }


    [Fact]
    public async Task ConcurrentResumes_OnlyLeaseHolderCallsGateway()
    {
        await using var h = await CreateAsync();
        var fx = h.Fx;
        var starter = await PlanAsync(fx, Plan.StarterCode);
        var (company, ownerId) = await CompanyOnPlanAsync(fx, starter, NowUtc.AddDays(27 + starter.DurationDays));
        var payment = await AddPaidAsync(fx, new Payment
        {
            PayerUserId = ownerId, CompanyProfileId = company.Id, PlanId = starter.Id,
            Purpose = PaymentPurpose.EmployerPlan, Amount = 500_000, VnpTxnRef = "HJREFUND0040",
            VnpRefundRequestId = "0123456789abcdef0123456789abcdef",
            DurationDaysSnapshot = starter.DurationDays
        });
        var claimed = await fx.Db.Payments.SingleAsync(p => p.Id == payment.Id);
        claimed.Status = PaymentStatus.Refunding;
        await fx.Db.SaveChangesAsync();
        fx.Db.ChangeTracker.Clear();

        h.VnPay.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstTask = h.Service.RefundPaymentAsync(payment.Id, "First resume");
        await h.VnPay.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(fx.Connection).Options;
        await using var secondContext = new ApplicationDbContext(options);
        var secondService = new AdminBillingService(
            secondContext,
            new AdminAuditService(secondContext, fx.HttpContextAccessor, fx.AuthStateProvider),
            Options.Create(new BillingOptions { FeaturedDays = 7 }),
            h.VnPay,
            NullLogger<AdminBillingService>.Instance,
            new FakeTimeProvider(Now));
        var second = await secondService.RefundPaymentAsync(payment.Id, "Second resume");

        Assert.Equal(ServiceErrorType.Conflict, second.ErrorType);
        Assert.Single(h.VnPay.Calls);

        h.VnPay.Gate.SetResult();
        var first = await firstTask.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(first.Success, string.Join("; ", first.Errors));
        Assert.Single(h.VnPay.Calls);
        var stored = await fx.Db.Payments.AsNoTracking().SingleAsync(p => p.Id == payment.Id);
        Assert.Equal(PaymentStatus.Refunded, stored.Status);
        Assert.Null(stored.RefundLeaseExpiresAt);
        Assert.Equal(NowUtc.AddDays(27),
            (await fx.Db.CompanyProfiles.AsNoTracking().SingleAsync(c => c.Id == company.Id)).PlanExpiresAt);
        Assert.Single(await fx.Db.AdminAuditLogs.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task Refund_LegacyBlankRequestId_ConcurrentFinalize_ReturnsConflictInsteadOfThrowing()
    {
        await using var h = await CreateAsync();
        var fx = h.Fx;
        var starter = await PlanAsync(fx, Plan.StarterCode);
        var (company, ownerId) = await CompanyOnPlanAsync(fx, starter, NowUtc.AddDays(27 + starter.DurationDays));
        var payment = await AddPaidAsync(fx, new Payment
        {
            PayerUserId = ownerId, CompanyProfileId = company.Id, PlanId = starter.Id,
            Purpose = PaymentPurpose.EmployerPlan, Amount = 500_000, VnpTxnRef = "HJREFUND0050",
            DurationDaysSnapshot = starter.DurationDays
        });
        var claimed = await fx.Db.Payments.SingleAsync(p => p.Id == payment.Id);
        claimed.Status = PaymentStatus.Refunding;
        await fx.Db.SaveChangesAsync();
        fx.Db.ChangeTracker.Clear();

        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(fx.Connection).Options;
        await using var staleContext = new ApplicationDbContext(options);
        _ = await staleContext.Payments.Include(row => row.Plan).SingleAsync(p => p.Id == payment.Id);
        var staleService = new AdminBillingService(
            staleContext,
            new AdminAuditService(staleContext, fx.HttpContextAccessor, fx.AuthStateProvider),
            Options.Create(new BillingOptions { FeaturedDays = 7 }),
            h.VnPay,
            NullLogger<AdminBillingService>.Instance,
            new FakeTimeProvider(Now));

        var winner = await fx.Db.Payments.SingleAsync(p => p.Id == payment.Id);
        winner.Status = PaymentStatus.Refunded;
        winner.RefundedAt = NowUtc;
        await fx.Db.SaveChangesAsync();
        fx.Db.ChangeTracker.Clear();

        var result = await staleService.RefundPaymentAsync(payment.Id, "Resume legacy refund");

        Assert.Equal(ServiceErrorType.Conflict, result.ErrorType);
        Assert.Empty(h.VnPay.Calls);
    }

    private static async Task AssertUnchangedAsync(TestFixture fx, int paymentId, int companyId, DateTime expiresAt)
    {
        fx.Db.ChangeTracker.Clear();
        var stored = await fx.Db.Payments.AsNoTracking().SingleAsync(p => p.Id == paymentId);
        Assert.Equal((PaymentStatus.Paid, (DateTime?)null), (stored.Status, stored.RefundedAt));
        Assert.Equal(expiresAt, (await fx.Db.CompanyProfiles.AsNoTracking().SingleAsync(c => c.Id == companyId)).PlanExpiresAt);
        Assert.Empty(await fx.Db.AdminAuditLogs.ToListAsync());
    }
}
