using System.Globalization;
using hotjob.Data;
using hotjob.DTOs.Billing;
using hotjob.Models.Billing;
using hotjob.Models.Job;
using hotjob.Models.Users;
using hotjob.Services.Common;
using Microsoft.EntityFrameworkCore;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore.Infrastructure;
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
    private const string FeaturedRefundRequiredNote = "Refund required: job deleted";
    private const string PlanRefundRequiredNote = "Refund required: plan could not be granted";
    private const string PremiumRefundRequiredNote = "Refund required: premium could not be granted";
    private const string SupersededCheckoutNote = "Superseded by a newer checkout";

    private static string RefundRequiredNoteFor(PaymentPurpose purpose) => purpose switch
    {
        PaymentPurpose.EmployerPlan => PlanRefundRequiredNote,
        PaymentPurpose.CandidatePremium => PremiumRefundRequiredNote,
        _ => FeaturedRefundRequiredNote
    };

    private static bool IsRefundRequired(Payment payment) =>
        payment.Note is not null
        && payment.Note.StartsWith("Refund required:", StringComparison.Ordinal);

    private enum GrantOutcome { Granted, NotFound, Conflict }

    private enum GatewayPersistOutcome { PersistedUnconfirmed, Claimed, Failed }

    private sealed class GrantConflictException : Exception;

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

        if (job.Status != JobStatus.Published
            || (job.ExpiryDate is { } jobExpiry && jobExpiry <= timeProvider.GetUtcNow().UtcDateTime))
        {
            return ServiceResult<CheckoutResponse>.Fail(
                ServiceErrorType.Validation, "Only published jobs can be featured.");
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
        // VNPay 2.1.0 sends vnp_CurrCode on the payment request but not on the
        // return/IPN payload, so only reject a currency that was actually sent.
        var currencyMismatch = !string.IsNullOrEmpty(callback.CurrCode)
            && !string.Equals(callback.CurrCode, "VND", StringComparison.OrdinalIgnoreCase);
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

            for (var attempt = 0; ; attempt++)
            {
                if (payment.Status == PaymentStatus.Pending)
                {
                    payment.Status = isLate ? PaymentStatus.Expired : PaymentStatus.Failed;
                }

                try
                {
                    await dbContext.SaveChangesAsync(cancellationToken);
                    break;
                }
                catch (DbUpdateConcurrencyException) when (attempt == 0)
                {
                    dbContext.ChangeTracker.Clear();
                    var reloaded = await ReloadPaymentAsync(callback.TxnRef!, cancellationToken);
                    if (reloaded is null
                        || reloaded.Status is PaymentStatus.Paid or PaymentStatus.Refunded or PaymentStatus.Refunding)
                    {
                        return new VnPayProcessResult(
                            "02", "Transaction already confirmed", Granted: false, purpose, amount, payment.VnpTxnRef);
                    }

                    payment = reloaded;
                    RecordGatewayResult(payment, callback);
                }
                catch (DbUpdateConcurrencyException)
                {
                    dbContext.ChangeTracker.Clear();
                    var persistOutcome = await TryPersistGatewayResultAsync(
                        callback.TxnRef!, callback, cancellationToken);
                    return new VnPayProcessResult(
                        persistOutcome == GatewayPersistOutcome.Claimed ? "02" : "97",
                        persistOutcome == GatewayPersistOutcome.Claimed
                            ? "Transaction already confirmed"
                            : "Processing conflict; retry",
                        Granted: false, purpose, amount, payment.VnpTxnRef);
                }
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

        // Recovery replay: the Paid commit carries the refund-required note in the same save,
        // so a crash before the system refund can be resumed by a redelivered callback.
        if (payment.Status is PaymentStatus.Paid or PaymentStatus.Refunding
            && IsRefundRequired(payment))
        {
            var refundSettled = await TryRefundUngrantedAsync(payment, now, cancellationToken);
            return new VnPayProcessResult(
                refundSettled ? "00" : "97",
                !refundSettled
                    ? "Refund in progress; retry"
                    : payment.Status == PaymentStatus.Refunded ? "Payment refunded" : "Confirm Success",
                Granted: false, purpose, amount, payment.VnpTxnRef);
        }

        if (payment.Status is PaymentStatus.Paid or PaymentStatus.Refunded or PaymentStatus.Refunding)
        {
            return new VnPayProcessResult(
                "02", "Transaction already confirmed", Granted: false, purpose, amount, payment.VnpTxnRef);
        }

        for (var attempt = 0; ; attempt++)
        {
            // Recomputed per attempt: a conflict reload can surface an Expired + superseded
            // row that must never grant over the newer checkout (even if the buyer paid its URL).
            var superseded = payment.Status == PaymentStatus.Expired
                && payment.Note == SupersededCheckoutNote;

            GrantOutcome outcome;
            Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction? transaction = null;
            try
            {
                // Entitlement update and the Pending/Failed/Expired -> Paid claim commit together:
                // a conditional ExecuteUpdate that loses rolls the whole transaction back.
                transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
                outcome = superseded
                    ? GrantOutcome.NotFound
                    : await GrantAsync(payment, now.UtcDateTime, cancellationToken);
                if (outcome == GrantOutcome.Conflict)
                {
                    throw new GrantConflictException();
                }

                payment.Status = PaymentStatus.Paid;
                payment.PaidAt = now.UtcDateTime;
                if (outcome != GrantOutcome.Granted)
                {
                    // Recovery flag lands in the same save as Paid, so a crash before the
                    // system refund is resumable from the note alone. The gateway is never
                    // told success while nothing was granted without a refund attempt.
                    payment.Note = RefundRequiredNoteFor(payment.Purpose);
                }

                await dbContext.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is DbUpdateConcurrencyException or GrantConflictException)
            {
                if (transaction is not null)
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                    await transaction.DisposeAsync();
                }

                dbContext.ChangeTracker.Clear();
                var reloaded = await ReloadPaymentAsync(callback.TxnRef!, cancellationToken);
                if (reloaded is null
                    || reloaded.Status is PaymentStatus.Paid or PaymentStatus.Refunded or PaymentStatus.Refunding)
                {
                    return new VnPayProcessResult(
                        "02", "Transaction already confirmed", Granted: false, purpose, amount, payment.VnpTxnRef);
                }

                if (attempt >= 2)
                {
                    var persistOutcome = await TryPersistGatewayResultAsync(
                        callback.TxnRef!, callback, cancellationToken);
                    return new VnPayProcessResult(
                        persistOutcome == GatewayPersistOutcome.Claimed ? "02" : "97",
                        persistOutcome == GatewayPersistOutcome.Claimed
                            ? "Transaction already confirmed"
                            : "Processing conflict; retry",
                        Granted: false, purpose, amount, payment.VnpTxnRef);
                }

                payment = reloaded;
                RecordGatewayResult(payment, callback);
                continue;
            }
            finally
            {
                if (transaction is not null)
                {
                    await transaction.DisposeAsync();
                }
            }

            if (outcome != GrantOutcome.Granted)
            {
                var refundSettled = await TryRefundUngrantedAsync(payment, now, cancellationToken);

                return new VnPayProcessResult(
                    refundSettled ? "00" : "97",
                    !refundSettled
                        ? "Refund in progress; retry"
                        : payment.Status == PaymentStatus.Refunded ? "Payment refunded" : "Confirm Success",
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

        Expression<Func<Payment, bool>> SamePending(DateTime windowFrom, DateTime windowTo) => row =>
            row.Status == PaymentStatus.Pending
            && row.PayerUserId == userId
            && row.CompanyProfileId == companyProfileId
            && row.CandidateId == candidateId
            && row.Purpose == purpose
            && row.PlanId == planId
            && row.JobPostingId == jobId
            && row.Amount == amount
            && row.CreatedAt > windowFrom
            && row.CreatedAt <= windowTo;

        var windowStart = now.UtcDateTime.AddMinutes(-billingOptions.Value.PaymentWindowMinutes);
        var existing = await dbContext.Payments.AsNoTracking()
            .FirstOrDefaultAsync(SamePending(windowStart, now.UtcDateTime), cancellationToken);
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
            JobQuotaSnapshot = purpose == PaymentPurpose.EmployerPlan ? plan?.JobQuota : null,
            Status = PaymentStatus.Pending,
            CreatedAt = now.UtcDateTime,
            VnpTxnRef = NewTxnRef(now)
        };

        // Build the URL before persisting so a gateway configuration failure leaves no orphan row.
        var paymentUrl = vnPay.CreatePaymentUrl(payment, clientIp, now);

        // Serialize checkout creation per purchaser: the anchor-row lock (same touch-lock
        // pattern as candidate grants) is held until commit, so recheck + supersede + insert
        // below is atomic against a concurrent differing checkout for the same company/candidate.
        // The whole transaction retries on a Status-token conflict: a callback or the expiry
        // sweep can flip a superseded Pending row between select and save, which must recheck
        // with fresh reads instead of aborting checkout creation.
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
                if (companyProfileId is { } lockCompanyId)
                {
                    await dbContext.CompanyProfiles
                        .Where(row => row.Id == lockCompanyId)
                        .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.CompanyName, row => row.CompanyName), cancellationToken);
                }
                else if (candidateId is { } lockCandidateId)
                {
                    await dbContext.Candidates
                        .Where(row => row.Id == lockCandidateId)
                        .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.FullName, row => row.FullName), cancellationToken);
                }

                // Recheck under the lock with a fresh window: a concurrent identical checkout may
                // have committed since the fast-path check above.
                var recheckNow = timeProvider.GetUtcNow().UtcDateTime;
                var recheckWindowStart = recheckNow.AddMinutes(-billingOptions.Value.PaymentWindowMinutes);
                var racedExisting = await dbContext.Payments.AsNoTracking()
                    .FirstOrDefaultAsync(SamePending(recheckWindowStart, recheckNow), cancellationToken);
                if (racedExisting is not null)
                {
                    var racedUrl = vnPay.CreatePaymentUrl(
                        racedExisting, clientIp, new DateTimeOffset(racedExisting.CreatedAt, TimeSpan.Zero));
                    return ServiceResult<CheckoutResponse>.Ok(new CheckoutResponse(
                        racedExisting.Id,
                        racedExisting.VnpTxnRef,
                        racedExisting.Amount,
                        racedExisting.Purpose.ToString(),
                        racedUrl));
                }

                // A newer checkout supersedes this purchaser's still-open differing checkouts
                // (different plan, amount or job): the old rows expire marked, so their callbacks
                // refund instead of overwriting this purchase. The identical in-window checkout
                // above is reused instead and never reaches here.
                // Tracked update (not ExecuteUpdate) so this context's instances stay coherent:
                // a callback processed on the same context must observe Expired + the marker.
                var supersededRows = await dbContext.Payments
                    .Where(row => row.Status == PaymentStatus.Pending
                        && row.Purpose == purpose
                        && row.CompanyProfileId == companyProfileId
                        && row.CandidateId == candidateId
                        && (row.PlanId != planId || row.Amount != amount || row.JobPostingId != jobId))
                    .ToListAsync(cancellationToken);
                foreach (var row in supersededRows)
                {
                    row.Status = PaymentStatus.Expired;
                    row.Note = SupersededCheckoutNote;
                }

                if (supersededRows.Count > 0)
                {
                    await dbContext.SaveChangesAsync(cancellationToken);
                }

                dbContext.Payments.Add(payment);
                try
                {
                    await dbContext.SaveChangesAsync(cancellationToken);
                }
                catch (DbUpdateException)
                {
                    // A concurrent checkout won the insert race; reload with a fresh window (the winner
                    // was inserted after this caller's original now) and reuse its pending row.
                    dbContext.ChangeTracker.Clear();
                    var reloadNow = timeProvider.GetUtcNow().UtcDateTime;
                    var reloadWindowStart = reloadNow.AddMinutes(-billingOptions.Value.PaymentWindowMinutes);
                    var winner = await dbContext.Payments.AsNoTracking()
                        .FirstOrDefaultAsync(SamePending(reloadWindowStart, reloadNow), cancellationToken);
                    if (winner is null)
                    {
                        throw;
                    }

                    var winnerUrl = vnPay.CreatePaymentUrl(
                        winner, clientIp, new DateTimeOffset(winner.CreatedAt, TimeSpan.Zero));
                    return ServiceResult<CheckoutResponse>.Ok(new CheckoutResponse(
                        winner.Id,
                        winner.VnpTxnRef,
                        winner.Amount,
                        winner.Purpose.ToString(),
                        winnerUrl));
                }

                await transaction.CommitAsync(cancellationToken);

                return ServiceResult<CheckoutResponse>.Ok(new CheckoutResponse(
                    payment.Id,
                    payment.VnpTxnRef,
                    payment.Amount,
                    payment.Purpose.ToString(),
                    paymentUrl));
            }
            catch (DbUpdateConcurrencyException) when (attempt < 2)
            {
                dbContext.ChangeTracker.Clear();
                payment.Id = 0;
            }
        }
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

    private async Task<GrantOutcome> GrantAsync(Payment payment, DateTime now, CancellationToken cancellationToken)
    {
        return payment.Purpose switch
        {
            PaymentPurpose.EmployerPlan => await GrantEmployerPlanAsync(payment, now, cancellationToken),
            PaymentPurpose.EmployerFeatured => await GrantFeaturedAsync(payment, now, cancellationToken),
            PaymentPurpose.CandidatePremium => await GrantCandidatePremiumAsync(payment, now, cancellationToken),
            _ => GrantOutcome.NotFound
        };
    }

    private Task<Payment?> ReloadPaymentAsync(string txnRef, CancellationToken cancellationToken) =>
        dbContext.Payments
            .Include(row => row.Plan)
            .FirstOrDefaultAsync(row => row.VnpTxnRef == txnRef, cancellationToken);

    // Last resort after repeated conflicts: persist the gateway result in a fresh context so the
    // transaction number is never lost. Tri-state: persisted-and-still-unconfirmed and failed
    // both map to a retryable gateway reply; only a winner-claimed row maps to terminal 02.
    private async Task<GatewayPersistOutcome> TryPersistGatewayResultAsync(
        string txnRef, VnPayCallbackResult callback, CancellationToken cancellationToken)
    {
        try
        {
            var options = dbContext.GetService<DbContextOptions<ApplicationDbContext>>();
            await using var fresh = new ApplicationDbContext(options);
            var row = await fresh.Payments
                .FirstOrDefaultAsync(payment => payment.VnpTxnRef == txnRef, cancellationToken);
            if (row is null)
            {
                return GatewayPersistOutcome.Failed;
            }

            RecordGatewayResult(row, callback);
            await fresh.SaveChangesAsync(cancellationToken);
            return row.Status is PaymentStatus.Paid or PaymentStatus.Refunded or PaymentStatus.Refunding
                ? GatewayPersistOutcome.Claimed
                : GatewayPersistOutcome.PersistedUnconfirmed;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not persist gateway result for {TxnRef} in a fresh context.", txnRef);
            return GatewayPersistOutcome.Failed;
        }
    }

    // A paid payment whose entitlement cannot be granted (job deleted, company/candidate or
    // plan gone, checkout superseded): the buyer paid for nothing, so refund it here.
    // Claim Paid -> Refunding and persist the
    // RequestId BEFORE calling the gateway, mirroring the admin refund path; an existing
    // Refunding row (recovery replay) resumes under a short-lived lease with the same RequestId.
    // Returns true only when this caller persisted Refunded. Every other exit (lost claim or
    // lease, gateway exception, refusal, unverifiable answer, record failure) returns false so
    // the caller replies 97 and VNPay redelivers, resuming from the Paid/Refunding recovery note.
    private async Task<bool> TryRefundUngrantedAsync(Payment payment, DateTimeOffset now, CancellationToken cancellationToken)
    {
        DateTime? refundLeaseExpiry = null;
        if (payment.Status == PaymentStatus.Paid)
        {
            if (string.IsNullOrWhiteSpace(payment.VnpRefundRequestId))
            {
                payment.VnpRefundRequestId = Guid.NewGuid().ToString("N");
            }

            payment.Status = PaymentStatus.Refunding;
            // Lease lands in the same conditional claim save: a concurrent replay that loads
            // Refunding afterwards sees the held lease and backs off instead of racing the
            // gateway while this claimer is still in flight.
            // Expiry from the clock at claim time, not callback-entry now: a pre-claim stall
            // longer than the lease duration must not birth an already-expired lease.
            refundLeaseExpiry = PaymentRefundLease.LeaseExpiry(timeProvider.GetUtcNow().UtcDateTime);
            payment.RefundLeaseExpiresAt = refundLeaseExpiry;
            try
            {
                await dbContext.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateConcurrencyException)
            {
                logger.LogInformation(
                    "System refund for {TxnRef} lost the refund claim; leaving it to the winner.",
                    payment.VnpTxnRef);
                dbContext.ChangeTracker.Clear();
                return false;
            }
        }
        else if (payment.Status == PaymentStatus.Refunding)
        {
            if (string.IsNullOrWhiteSpace(payment.VnpRefundRequestId))
            {
                payment.VnpRefundRequestId = Guid.NewGuid().ToString("N");
                if (!await SaveRefundAsync(payment, cancellationToken))
                {
                    return false;
                }
            }

            refundLeaseExpiry = await PaymentRefundLease.TryAcquireAsync(
                dbContext, payment.Id, timeProvider.GetUtcNow().UtcDateTime, cancellationToken);
            if (refundLeaseExpiry is null)
            {
                logger.LogInformation(
                    "System refund for {TxnRef} lost the resume lease; leaving it to the holder.",
                    payment.VnpTxnRef);
                return false;
            }
        }
        else
        {
            return payment.Status == PaymentStatus.Refunded;
        }

        try
        {
            VnPayRefundResult gateway;
            try
            {
                gateway = await vnPay.RefundAsync(payment, "system", now, cancellationToken);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                // Ambiguous: stay Refunding with the recovery note; a replayed callback resumes it.
                logger.LogError(ex, "Automatic refund for payment {TxnRef} failed before a usable answer; stays Refunding.", payment.VnpTxnRef);
                return false;
            }

            if (!gateway.IsSuccess)
            {
                if (gateway.IsValidSignature)
                {
                    logger.LogError(
                        "Automatic refund refused for payment {TxnRef}: {ResponseCode} {Message}.",
                        payment.VnpTxnRef, gateway.ResponseCode, gateway.Message);
                    payment.Status = PaymentStatus.Paid;
                    if (!await SaveRefundAsync(payment, cancellationToken))
                    {
                        logger.LogError(
                            "Could not release the system refund claim for {TxnRef}; a replay will reconcile it.",
                            payment.VnpTxnRef);
                    }
                }
                else
                {
                    logger.LogError(
                        "Automatic refund for payment {TxnRef} returned an unverifiable answer; stays Refunding.",
                        payment.VnpTxnRef);
                }

                return false;
            }

            payment.Status = PaymentStatus.Refunded;
            payment.RefundedAt = now.UtcDateTime;
            payment.VnpRefundTransactionNo = gateway.TransactionNo is { Length: > 50 } no ? no[..50] : gateway.TransactionNo;
            payment.Note = null;
            if (!await SaveRefundAsync(payment, cancellationToken))
            {
                logger.LogError(
                    "Could not record the system refund for {TxnRef}; a replay will reconcile it.",
                    payment.VnpTxnRef);
                return false;
            }

            logger.LogInformation(
                "System-refunded ungranted payment {TxnRef} ({Purpose}), VNPay refund #{RefundNo}.",
                payment.VnpTxnRef, payment.Purpose, payment.VnpRefundTransactionNo);
        }
        finally
        {
            if (refundLeaseExpiry is { } leaseExpiry)
            {
                await PaymentRefundLease.ReleaseAsync(dbContext, payment.Id, leaseExpiry, cancellationToken);
            }
        }

        return true;
    }

    // Saves a system-refund mutation with one reload retry on a Status-token conflict,
    // copying the intended fields onto the fresh row (admin path pattern). Returns false
    // when the row moved on without us (winner owns the outcome) or the retry also loses.
    private async Task<bool> SaveRefundAsync(Payment payment, CancellationToken cancellationToken)
    {
        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            dbContext.ChangeTracker.Clear();
            var reloaded = await dbContext.Payments
                .Include(row => row.Plan)
                .FirstOrDefaultAsync(row => row.Id == payment.Id, cancellationToken);
            if (reloaded is null || reloaded.Status != PaymentStatus.Refunding)
            {
                dbContext.ChangeTracker.Clear();
                return false;
            }

            reloaded.Status = payment.Status;
            reloaded.RefundedAt = payment.RefundedAt;
            reloaded.VnpRefundTransactionNo = payment.VnpRefundTransactionNo;
            reloaded.VnpRefundRequestId = payment.VnpRefundRequestId;
            reloaded.Note = payment.Note;
            reloaded.VnpTransactionNo = payment.VnpTransactionNo;
            reloaded.VnpResponseCode = payment.VnpResponseCode;
            reloaded.VnpBankCode = payment.VnpBankCode;
            reloaded.VnpPayDate = payment.VnpPayDate;
            try
            {
                await dbContext.SaveChangesAsync(cancellationToken);
                return true;
            }
            catch (DbUpdateConcurrencyException)
            {
                dbContext.ChangeTracker.Clear();
                return false;
            }
        }
    }


    private async Task<GrantOutcome> GrantEmployerPlanAsync(
        Payment payment,
        DateTime now,
        CancellationToken cancellationToken)
    {
        if (payment.CompanyProfileId is not { } companyId || payment.Plan is not { } plan)
        {
            logger.LogError("Payment {TxnRef} cannot grant an employer plan: missing company or plan.", payment.VnpTxnRef);
            return GrantOutcome.NotFound;
        }

        var company = await dbContext.CompanyProfiles
            .FirstOrDefaultAsync(profile => profile.Id == companyId, cancellationToken);
        if (company is null)
        {
            logger.LogError("Payment {TxnRef} cannot grant a plan: company {CompanyId} is gone.", payment.VnpTxnRef, companyId);
            return GrantOutcome.NotFound;
        }

        var durationDays = payment.DurationDaysSnapshot ?? plan.DurationDays;
        var originalPlanId = company.PlanId;
        var originalExpiry = company.PlanExpiresAt;
        var grant = EntitlementGrants.ComputeEmployerPlan(
            originalPlanId, originalExpiry, plan, durationDays, now);
        var updated = grant.StartedAt is { } startedAt
            ? await dbContext.CompanyProfiles
                .Where(row => row.Id == companyId && row.PlanId == originalPlanId && row.PlanExpiresAt == originalExpiry)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(row => row.PlanId, grant.PlanId)
                    .SetProperty(row => row.PlanExpiresAt, grant.ExpiresAt)
                    .SetProperty(row => row.PlanStartedAt, startedAt),
                    cancellationToken)
            : await dbContext.CompanyProfiles
                .Where(row => row.Id == companyId && row.PlanId == originalPlanId && row.PlanExpiresAt == originalExpiry)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(row => row.PlanId, grant.PlanId)
                    .SetProperty(row => row.PlanExpiresAt, grant.ExpiresAt),
                    cancellationToken);
        dbContext.Entry(company).State = EntityState.Detached;
        return updated == 1 ? GrantOutcome.Granted : GrantOutcome.Conflict;
    }

    private async Task<GrantOutcome> GrantFeaturedAsync(
        Payment payment,
        DateTime now,
        CancellationToken cancellationToken)
    {
        if (payment.JobPostingId is not { } jobId)
        {
            logger.LogWarning("Payment {TxnRef} has no job to feature (deleted after checkout).", payment.VnpTxnRef);
            return GrantOutcome.NotFound;
        }

        var job = await dbContext.JobPostings
            .Include(posting => posting.Company)
            .FirstOrDefaultAsync(posting => posting.Id == jobId, cancellationToken);
        if (job is null)
        {
            logger.LogWarning("Payment {TxnRef} cannot feature job {JobId}: it no longer exists.", payment.VnpTxnRef, jobId);
            return GrantOutcome.NotFound;
        }

        // Re-verify at grant time, not just checkout: a job/company that stopped being
        // visible after checkout was paid for nothing, so refund instead of burning the window.
        // shortcut: if a granted job later leaves Published (e.g. PendingApproval), FeaturedUntil
        // keeps ticking and is not paused or extended; upgrade only if paid featured time must
        // be paused while the job is invisible.
        if (job.Status != JobStatus.Published
            || (job.ExpiryDate is { } expiry && expiry <= now)
            || job.Company.Status != CompanyStatus.Approved
            || !job.Company.IsActive)
        {
            logger.LogWarning(
                "Payment {TxnRef} cannot feature job {JobId}: job is {JobStatus}, past its expiry date, or its company is not approved and active.",
                payment.VnpTxnRef, jobId, job.Status);
            return GrantOutcome.NotFound;
        }

        // Company anchor lock first, matching checkout creation's company -> payment order,
        // so a featured grant cannot deadlock against a concurrent checkout supersede.
        await dbContext.CompanyProfiles
            .Where(row => row.Id == job.CompanyProfileId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.CompanyName, row => row.CompanyName), cancellationToken);

        var durationDays = payment.DurationDaysSnapshot ?? billingOptions.Value.FeaturedDays;
        var originalUntil = job.FeaturedUntil;
        var newUntil = EntitlementGrants.ComputeFeatured(originalUntil, durationDays, now);
        var updated = await dbContext.JobPostings
            .Where(row => row.Id == jobId && row.FeaturedUntil == originalUntil)
            .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.FeaturedUntil, newUntil), cancellationToken);
        dbContext.Entry(job).State = EntityState.Detached;
        return updated == 1 ? GrantOutcome.Granted : GrantOutcome.Conflict;
    }

    private async Task<GrantOutcome> GrantCandidatePremiumAsync(
        Payment payment,
        DateTime now,
        CancellationToken cancellationToken)
    {
        if (payment.CandidateId is not { } candidateId || payment.Plan is not { } plan)
        {
            logger.LogError("Payment {TxnRef} cannot grant Premium: missing candidate or plan.", payment.VnpTxnRef);
            return GrantOutcome.NotFound;
        }

        var candidate = await dbContext.Candidates
            .FirstOrDefaultAsync(profile => profile.Id == candidateId, cancellationToken);
        if (candidate is null)
        {
            logger.LogError("Payment {TxnRef} cannot grant Premium: candidate {CandidateId} is gone.", payment.VnpTxnRef, candidateId);
            return GrantOutcome.NotFound;
        }

        var durationDays = payment.DurationDaysSnapshot ?? plan.DurationDays;
        var originalPlanId = candidate.PremiumPlanId;
        var originalUntil = candidate.PremiumUntil;
        var grant = EntitlementGrants.ComputeCandidatePremium(originalUntil, durationDays, now);
        var updated = grant.StartedAt is { } startedAt
            ? await dbContext.Candidates
                .Where(row => row.Id == candidateId
                    && row.PremiumPlanId == originalPlanId
                    && row.PremiumUntil == originalUntil)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(row => row.PremiumPlanId, plan.Id)
                    .SetProperty(row => row.PremiumUntil, grant.PremiumUntil)
                    .SetProperty(row => row.BoostUntil, grant.PremiumUntil)
                    .SetProperty(row => row.PremiumStartedAt, startedAt),
                    cancellationToken)
            : await dbContext.Candidates
                .Where(row => row.Id == candidateId
                    && row.PremiumPlanId == originalPlanId
                    && row.PremiumUntil == originalUntil)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(row => row.PremiumPlanId, plan.Id)
                    .SetProperty(row => row.PremiumUntil, grant.PremiumUntil)
                    .SetProperty(row => row.BoostUntil, grant.PremiumUntil),
                    cancellationToken);
        dbContext.Entry(candidate).State = EntityState.Detached;
        return updated == 1 ? GrantOutcome.Granted : GrantOutcome.Conflict;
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
