using System.Globalization;
using hotjob.Data;
using hotjob.DTOs.Billing;
using hotjob.Models.Billing;
using hotjob.Models.Job;
using hotjob.Models.Users;
using hotjob.Services.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace hotjob.Services.Billing;

/// <summary>
/// VNPay checkout and callback processing. Money is always taken from the stored payment,
/// never from the callback, and the entitlement grant happens in the same SaveChanges as the
/// Pending → Paid claim (the Payment.Status concurrency token makes a replayed delivery lose).
/// </summary>
public sealed class BillingService(
    ApplicationDbContext dbContext,
    IVnPayService vnPay,
    IOptions<BillingOptions> billingOptions,
    TimeProvider timeProvider,
    ILogger<BillingService> logger) : IBillingService
{
    public async Task<ServiceResult<CheckoutResponse>> CreateEmployerPlanCheckoutAsync(
        string userId,
        string planCode,
        string clientIp,
        CancellationToken cancellationToken = default)
    {
        if (!vnPay.IsConfigured)
        {
            return ServiceResult<CheckoutResponse>.Fail(
                ServiceErrorType.Validation, "Online payment is not configured.");
        }

        var employer = await GetOwnerEmployerAsync(userId, cancellationToken);
        if (employer is null)
        {
            return ServiceResult<CheckoutResponse>.Fail(
                ServiceErrorType.Unauthorized,
                "Only the owner of an approved, active company can purchase a plan.");
        }

        var plan = await dbContext.Plans.FirstOrDefaultAsync(
            candidate => candidate.Code == planCode
                && candidate.Audience == PlanAudience.Employer
                && candidate.IsActive,
            cancellationToken);
        if (plan is null || plan.Price <= 0)
        {
            return ServiceResult<CheckoutResponse>.Fail(
                ServiceErrorType.Validation, "This plan is not available for purchase.");
        }

        return await CreateCheckoutAsync(
            userId,
            employer.CompanyProfileId,
            candidateId: null,
            PaymentPurpose.EmployerPlan,
            plan,
            jobId: null,
            plan.Price,
            plan.DurationDays,
            clientIp,
            cancellationToken);
    }

    public async Task<ServiceResult<CheckoutResponse>> CreateFeaturedCheckoutAsync(
        string userId,
        int jobId,
        string clientIp,
        CancellationToken cancellationToken = default)
    {
        if (!vnPay.IsConfigured)
        {
            return ServiceResult<CheckoutResponse>.Fail(
                ServiceErrorType.Validation, "Online payment is not configured.");
        }

        var employer = await GetOwnerEmployerAsync(userId, cancellationToken);
        if (employer is null)
        {
            return ServiceResult<CheckoutResponse>.Fail(
                ServiceErrorType.Unauthorized,
                "Only the owner of an approved, active company can purchase a featured job.");
        }

        var job = await dbContext.JobPostings.FirstOrDefaultAsync(
            posting => posting.Id == jobId && posting.CompanyProfileId == employer.CompanyProfileId,
            cancellationToken);
        if (job is null)
        {
            return ServiceResult<CheckoutResponse>.Fail(ServiceErrorType.NotFound, "Job not found.");
        }

        if (job.Status is not (JobStatus.Draft or JobStatus.Published))
        {
            return ServiceResult<CheckoutResponse>.Fail(
                ServiceErrorType.Validation, "Only active jobs can be featured.");
        }

        var price = billingOptions.Value.FeaturedPrice;
        if (price <= 0 || price != decimal.Truncate(price))
        {
            return ServiceResult<CheckoutResponse>.Fail(
                ServiceErrorType.Validation, "Featured jobs are not available for purchase.");
        }

        return await CreateCheckoutAsync(
            userId,
            employer.CompanyProfileId,
            candidateId: null,
            PaymentPurpose.EmployerFeatured,
            plan: null,
            job.Id,
            price,
            billingOptions.Value.FeaturedDays,
            clientIp,
            cancellationToken);
    }

    public async Task<ServiceResult<CheckoutResponse>> CreateCandidatePremiumCheckoutAsync(
        string userId,
        string planCode,
        string clientIp,
        CancellationToken cancellationToken = default)
    {
        if (!vnPay.IsConfigured)
        {
            return ServiceResult<CheckoutResponse>.Fail(
                ServiceErrorType.Validation, "Online payment is not configured.");
        }

        var candidate = await dbContext.Candidates.FirstOrDefaultAsync(
            profile => profile.UserId == userId, cancellationToken);
        if (candidate is null)
        {
            return ServiceResult<CheckoutResponse>.Fail(
                ServiceErrorType.Unauthorized, "A candidate profile is required.");
        }

        var plan = await dbContext.Plans.FirstOrDefaultAsync(
            candidatePlan => candidatePlan.Code == planCode
                && candidatePlan.Audience == PlanAudience.Candidate
                && candidatePlan.IsActive,
            cancellationToken);
        if (plan is null || plan.Price <= 0)
        {
            return ServiceResult<CheckoutResponse>.Fail(
                ServiceErrorType.Validation, "This plan is not available for purchase.");
        }

        return await CreateCheckoutAsync(
            userId,
            companyProfileId: null,
            candidate.Id,
            PaymentPurpose.CandidatePremium,
            plan,
            jobId: null,
            plan.Price,
            plan.DurationDays,
            clientIp,
            cancellationToken);
    }

    public async Task<VnPayProcessResult> ProcessCallbackAsync(
        IReadOnlyDictionary<string, string?> query,
        CancellationToken cancellationToken = default)
    {
        var callback = vnPay.ValidateCallback(query);
        if (!callback.IsValidSignature)
        {
            logger.LogWarning("Rejected VNPay callback with an invalid signature.");
            return new VnPayProcessResult("97", "Invalid signature", Granted: false);
        }

        if (string.IsNullOrWhiteSpace(callback.TxnRef))
        {
            return new VnPayProcessResult("01", "Transaction not found", Granted: false);
        }

        var payment = await dbContext.Payments
            .Include(row => row.Plan)
            .FirstOrDefaultAsync(row => row.VnpTxnRef == callback.TxnRef, cancellationToken);
        if (payment is null)
        {
            return new VnPayProcessResult("01", "Transaction not found", Granted: false);
        }

        var purpose = payment.Purpose.ToString();
        var amount = payment.Amount;
        if (callback.AmountInCents != VnPayService.ToCents(amount))
        {
            logger.LogWarning(
                "VNPay amount mismatch for {TxnRef}: callback {CallbackAmount} vs stored {StoredAmount}.",
                payment.VnpTxnRef,
                callback.AmountInCents,
                VnPayService.ToCents(amount));
            return new VnPayProcessResult(
                "04", "Invalid amount", Granted: false, purpose, amount, payment.VnpTxnRef);
        }

        var configuredTmnCode = vnPay.TmnCode;
        var merchantMismatch = !string.IsNullOrEmpty(configuredTmnCode)
            && !string.Equals(callback.TmnCode, configuredTmnCode, StringComparison.Ordinal);
        var currencyMismatch = !string.Equals(
            callback.CurrCode, "VND", StringComparison.OrdinalIgnoreCase);
        if (merchantMismatch || currencyMismatch)
        {
            logger.LogWarning(
                "VNPay callback merchant/currency mismatch for {TxnRef}: tmn {CallbackTmn} curr {CallbackCurr}.",
                payment.VnpTxnRef, callback.TmnCode, callback.CurrCode);
            return new VnPayProcessResult(
                "97", "Invalid merchant or currency", Granted: false, purpose, amount, payment.VnpTxnRef);
        }

        // Record the gateway result before any status or window decision so a paid late
        // callback is never acknowledged and lost without its transaction number.
        RecordGatewayResult(payment, callback);
        var now = timeProvider.GetUtcNow();
        var isLate = now.UtcDateTime - payment.CreatedAt
            > TimeSpan.FromMinutes(billingOptions.Value.PaymentWindowMinutes);
        var isSuccess = callback.ResponseCode == "00" && callback.TransactionStatus == "00";

        if (!isSuccess)
        {
            if (payment.Status is PaymentStatus.Paid or PaymentStatus.Refunded or PaymentStatus.Refunding)
            {
                return new VnPayProcessResult(
                    "02", "Transaction already confirmed", Granted: false, purpose, amount, payment.VnpTxnRef);
            }

            if (payment.Status == PaymentStatus.Pending)
            {
                payment.Status = isLate ? PaymentStatus.Expired : PaymentStatus.Failed;
            }

            try
            {
                await dbContext.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateConcurrencyException)
            {
                dbContext.ChangeTracker.Clear();
                return new VnPayProcessResult(
                    "02", "Transaction already confirmed", Granted: false, purpose, amount, payment.VnpTxnRef);
            }

            logger.LogInformation(
                "VNPay payment {TxnRef} failed with response {ResponseCode}/{TransactionStatus}.",
                payment.VnpTxnRef,
                callback.ResponseCode,
                callback.TransactionStatus);
            return new VnPayProcessResult(
                "00",
                payment.Status == PaymentStatus.Expired ? "Payment expired" : "Payment failed",
                Granted: false, purpose, amount, payment.VnpTxnRef);
        }

        if (payment.Status is PaymentStatus.Paid or PaymentStatus.Refunded or PaymentStatus.Refunding)
        {
            return new VnPayProcessResult(
                "02", "Transaction already confirmed", Granted: false, purpose, amount, payment.VnpTxnRef);
        }

        for (var attempt = 0; ; attempt++)
        {
            payment.Status = PaymentStatus.Paid;
            payment.PaidAt = now.UtcDateTime;
            var granted = await GrantAsync(payment, now.UtcDateTime, cancellationToken);

            try
            {
                await dbContext.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateConcurrencyException) when (attempt == 0)
            {
                // Another delivery (or a concurrent grant) won first. Reload once: if this
                // payment was claimed, report 02; otherwise retry from fresh entitlement reads.
                dbContext.ChangeTracker.Clear();
                var reloaded = await dbContext.Payments
                    .Include(row => row.Plan)
                    .FirstOrDefaultAsync(row => row.VnpTxnRef == callback.TxnRef, cancellationToken);
                if (reloaded is null
                    || reloaded.Status is PaymentStatus.Paid or PaymentStatus.Refunded or PaymentStatus.Refunding)
                {
                    return new VnPayProcessResult(
                        "02", "Transaction already confirmed", Granted: false, purpose, amount, payment.VnpTxnRef);
                }

                payment = reloaded;
                RecordGatewayResult(payment, callback);
                continue;
            }
            catch (DbUpdateConcurrencyException)
            {
                dbContext.ChangeTracker.Clear();
                return new VnPayProcessResult(
                    "02", "Transaction already confirmed", Granted: false, purpose, amount, payment.VnpTxnRef);
            }

            if (!granted)
            {
                if (payment.Purpose == PaymentPurpose.EmployerFeatured)
                {
                    await TryRefundFeaturedAsync(payment, now, cancellationToken);
                }
                else
                {
                    logger.LogError(
                        "VNPay payment {TxnRef} confirmed but its entitlement could not be granted.",
                        payment.VnpTxnRef);
                }

                return new VnPayProcessResult(
                    "00",
                    payment.Status == PaymentStatus.Refunded ? "Payment refunded" : "Confirm Success",
                    Granted: false, purpose, amount, payment.VnpTxnRef);
            }

            logger.LogInformation(
                "VNPay payment {TxnRef} confirmed for {Purpose}; granted entitlement.",
                payment.VnpTxnRef,
                payment.Purpose);
            return new VnPayProcessResult(
                "00", "Confirm Success", Granted: true, purpose, amount, payment.VnpTxnRef);
        }
    }

    private async Task<ServiceResult<CheckoutResponse>> CreateCheckoutAsync(
        string userId,
        int? companyProfileId,
        int? candidateId,
        PaymentPurpose purpose,
        Plan? plan,
        int? jobId,
        decimal amount,
        int durationDaysSnapshot,
        string clientIp,
        CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var planId = plan?.Id;
        var windowStart = now.UtcDateTime.AddMinutes(-billingOptions.Value.PaymentWindowMinutes);
        var existing = await dbContext.Payments.AsNoTracking().FirstOrDefaultAsync(row =>
            row.Status == PaymentStatus.Pending
            && row.PayerUserId == userId
            && row.CompanyProfileId == companyProfileId
            && row.CandidateId == candidateId
            && row.Purpose == purpose
            && row.PlanId == planId
            && row.JobPostingId == jobId
            && row.Amount == amount
            && row.CreatedAt > windowStart
            && row.CreatedAt <= now.UtcDateTime,
            cancellationToken);
        if (existing is not null)
        {
            var existingUrl = vnPay.CreatePaymentUrl(
                existing, clientIp, new DateTimeOffset(existing.CreatedAt, TimeSpan.Zero));
            return ServiceResult<CheckoutResponse>.Ok(new CheckoutResponse(
                existing.Id,
                existing.VnpTxnRef,
                existing.Amount,
                existing.Purpose.ToString(),
                existingUrl));
        }

        var payment = new Payment
        {
            PayerUserId = userId,
            CompanyProfileId = companyProfileId,
            CandidateId = candidateId,
            Purpose = purpose,
            PlanId = plan?.Id,
            JobPostingId = jobId,
            Amount = amount,
            DurationDaysSnapshot = durationDaysSnapshot,
            Status = PaymentStatus.Pending,
            CreatedAt = now.UtcDateTime,
            VnpTxnRef = NewTxnRef(now)
        };

        // Build the URL before persisting so a gateway configuration failure leaves no orphan row.
        var paymentUrl = vnPay.CreatePaymentUrl(payment, clientIp, now);
        dbContext.Payments.Add(payment);
        await dbContext.SaveChangesAsync(cancellationToken);

        return ServiceResult<CheckoutResponse>.Ok(new CheckoutResponse(
            payment.Id,
            payment.VnpTxnRef,
            payment.Amount,
            payment.Purpose.ToString(),
            paymentUrl));
    }

    // A company (or owner) suspended by an admin cannot use what it would pay for, so it cannot pay.
    private async Task<Models.Users.Employer?> GetOwnerEmployerAsync(string userId, CancellationToken cancellationToken) =>
        await dbContext.Employers
            .Include(member => member.Company)
            .FirstOrDefaultAsync(
                member => member.UserId == userId
                    && member.IsOwner
                    && member.MembershipStatus == MembershipStatus.Active
                    && member.IsActive
                    && member.Company.Status == CompanyStatus.Approved
                    && member.Company.IsActive,
                cancellationToken);

    private async Task<bool> GrantAsync(Payment payment, DateTime now, CancellationToken cancellationToken)
    {
        return payment.Purpose switch
        {
            PaymentPurpose.EmployerPlan => await GrantEmployerPlanAsync(payment, now, cancellationToken),
            PaymentPurpose.EmployerFeatured => await GrantFeaturedAsync(payment, now, cancellationToken),
            PaymentPurpose.CandidatePremium => await GrantCandidatePremiumAsync(payment, now, cancellationToken),
            _ => false
        };
    }

    // The featured job can disappear between checkout and callback (its FK is SetNull): the
    // buyer paid for nothing, so refund it here; if that fails, flag the row for an admin.
    private async Task TryRefundFeaturedAsync(Payment payment, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(payment.VnpRefundRequestId))
        {
            payment.VnpRefundRequestId = Guid.NewGuid().ToString("N");
        }

        VnPayRefundResult gateway;
        try
        {
            gateway = await vnPay.RefundAsync(payment, "system", now, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogError(ex, "Automatic refund failed for featured payment {TxnRef}.", payment.VnpTxnRef);
            payment.Note = "Refund required: job deleted";
            await dbContext.SaveChangesAsync(cancellationToken);
            return;
        }

        if (!gateway.IsSuccess)
        {
            logger.LogError(
                "Automatic refund refused for featured payment {TxnRef}: {ResponseCode} {Message}.",
                payment.VnpTxnRef, gateway.ResponseCode, gateway.Message);
            payment.Note = "Refund required: job deleted";
            await dbContext.SaveChangesAsync(cancellationToken);
            return;
        }

        payment.Status = PaymentStatus.Refunded;
        payment.RefundedAt = now.UtcDateTime;
        payment.VnpRefundTransactionNo = gateway.TransactionNo is { Length: > 50 } no ? no[..50] : gateway.TransactionNo;
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    private async Task<bool> GrantEmployerPlanAsync(
        Payment payment,
        DateTime now,
        CancellationToken cancellationToken)
    {
        if (payment.CompanyProfileId is not { } companyId || payment.Plan is not { } plan)
        {
            logger.LogError("Payment {TxnRef} cannot grant an employer plan: missing company or plan.", payment.VnpTxnRef);
            return false;
        }

        var company = await dbContext.CompanyProfiles
            .FirstOrDefaultAsync(profile => profile.Id == companyId, cancellationToken);
        if (company is null)
        {
            logger.LogError("Payment {TxnRef} cannot grant a plan: company {CompanyId} is gone.", payment.VnpTxnRef, companyId);
            return false;
        }

        var durationDays = payment.DurationDaysSnapshot ?? plan.DurationDays;
        EntitlementGrants.ApplyEmployerPlan(company, plan, durationDays, now);
        return true;
    }

    private async Task<bool> GrantFeaturedAsync(
        Payment payment,
        DateTime now,
        CancellationToken cancellationToken)
    {
        if (payment.JobPostingId is not { } jobId)
        {
            logger.LogWarning("Payment {TxnRef} has no job to feature (deleted after checkout).", payment.VnpTxnRef);
            return false;
        }

        var job = await dbContext.JobPostings
            .FirstOrDefaultAsync(posting => posting.Id == jobId, cancellationToken);
        if (job is null)
        {
            logger.LogWarning("Payment {TxnRef} cannot feature job {JobId}: it no longer exists.", payment.VnpTxnRef, jobId);
            return false;
        }

        var durationDays = payment.DurationDaysSnapshot ?? billingOptions.Value.FeaturedDays;
        EntitlementGrants.ApplyFeatured(job, durationDays, now);
        return true;
    }

    private async Task<bool> GrantCandidatePremiumAsync(
        Payment payment,
        DateTime now,
        CancellationToken cancellationToken)
    {
        if (payment.CandidateId is not { } candidateId || payment.Plan is not { } plan)
        {
            logger.LogError("Payment {TxnRef} cannot grant Premium: missing candidate or plan.", payment.VnpTxnRef);
            return false;
        }

        var candidate = await dbContext.Candidates
            .FirstOrDefaultAsync(profile => profile.Id == candidateId, cancellationToken);
        if (candidate is null)
        {
            logger.LogError("Payment {TxnRef} cannot grant Premium: candidate {CandidateId} is gone.", payment.VnpTxnRef, candidateId);
            return false;
        }

        var durationDays = payment.DurationDaysSnapshot ?? plan.DurationDays;
        EntitlementGrants.ApplyCandidatePremium(candidate, plan, durationDays, now);
        return true;
    }

    private static void RecordGatewayResult(Payment payment, VnPayCallbackResult callback)
    {
        payment.VnpTransactionNo = Truncate(callback.TransactionNo, 50);
        payment.VnpResponseCode = Truncate(callback.ResponseCode, 10);
        payment.VnpBankCode = Truncate(callback.BankCode, 20);
        payment.VnpPayDate = Truncate(callback.PayDate, 14);
    }

    private static string? Truncate(string? value, int maxLength) =>
        string.IsNullOrWhiteSpace(value)
            ? null
            : value.Length <= maxLength ? value : value[..maxLength];

    private static string NewTxnRef(DateTimeOffset now) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"HJ{now.UtcDateTime:yyMMddHHmmss}{Guid.NewGuid():N}")[..24];
}
