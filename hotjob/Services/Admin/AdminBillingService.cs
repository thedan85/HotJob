using System.Globalization;
using System.Text.Json;
using hotjob.Data;
using hotjob.DTOs.Admin;
using hotjob.DTOs.Common;
using hotjob.Models.Admin;
using hotjob.Models.Billing;
using hotjob.Models.Job;
using hotjob.Models.Users;
using hotjob.Services.Billing;
using hotjob.Services.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace hotjob.Services.Admin;

/// <summary>Admin back office for payments, the plan catalogue and manual entitlement grants.</summary>
public interface IAdminBillingService
{
    /// <summary>Payments newest first, filtered by status, purpose, creation date and reference/payer email.</summary>
    Task<ServiceResult<PagedResponse<AdminPaymentListItemDto>>> ListPaymentsAsync(
        AdminPaymentQuery query, CancellationToken cancellationToken = default);

    Task<ServiceResult<IReadOnlyList<AdminPlanDto>>> ListPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>Edits name, price, quota, duration, availability and order. FREE stays free and on sale.</summary>
    Task<ServiceResult<AdminPlanDto>> UpdatePlanAsync(
        int planId, UpdatePlanRequest request, CancellationToken cancellationToken = default);

    /// <summary>Gives the company one period of an employer plan, stacking exactly like a VNPay purchase.</summary>
    Task<ServiceResult<AdminGrantResultDto>> GrantCompanyPlanAsync(
        int companyId, string planCode, string reason, CancellationToken cancellationToken = default, string? idempotencyKey = null);

    /// <summary>Takes back one manual plan period (stored duration), marking its payment Revoked.</summary>
    Task<ServiceResult<AdminGrantResultDto>> RevokeCompanyPlanAsync(
        int companyId, string reason, CancellationToken cancellationToken = default);

    /// <summary>Features an active job for <paramref name="days"/> days, extending a running window.</summary>
    Task<ServiceResult<AdminGrantResultDto>> GrantFeaturedAsync(
        int jobId, int days, string reason, CancellationToken cancellationToken = default, string? idempotencyKey = null);

    /// <summary>Ends a running feature window now.</summary>
    Task<ServiceResult<AdminGrantResultDto>> RevokeFeaturedAsync(
        int jobId, string reason, CancellationToken cancellationToken = default);

    /// <summary>Gives the candidate one period of a Premium plan, stacking exactly like a VNPay purchase.</summary>
    Task<ServiceResult<AdminGrantResultDto>> GrantCandidatePremiumAsync(
        string userId, string planCode, string reason, CancellationToken cancellationToken = default, string? idempotencyKey = null);

    /// <summary>Takes back one manual Premium period (stored duration), marking its payment Revoked.</summary>
    Task<ServiceResult<AdminGrantResultDto>> RevokeCandidatePremiumAsync(
        string userId, string reason, CancellationToken cancellationToken = default);

    /// <summary>
    /// Refunds a paid VNPay payment in full and takes back the time it bought. The payment only becomes
    /// Refunded after VNPay accepts the request with a verified response. A payment already in
    /// Refunding (crash/timeout after the claim) is resumed with its persisted request id.
    /// </summary>
    Task<ServiceResult<AdminRefundResultDto>> RefundPaymentAsync(
        int paymentId, string reason, CancellationToken cancellationToken = default);
}

public sealed class AdminBillingService(
    ApplicationDbContext dbContext,
    IAdminAuditService auditService,
    IOptions<BillingOptions> billingOptions,
    IVnPayService vnPay,
    ILogger<AdminBillingService> logger,
    TimeProvider? timeProvider = null) : IAdminBillingService
{
    public const string ManualGrantNotePrefix = "Manual admin grant: ";
    private const string ManualTxnRefPrefix = "MANUAL-";
    private const int MaxReasonLength = 300;
    private const int MaxFeaturedDays = 365;
    private const int MaxIdempotencyKeyLength = 128;

    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;

    // ------------------------------------------------------------------ payments

    public async Task<ServiceResult<PagedResponse<AdminPaymentListItemDto>>> ListPaymentsAsync(
        AdminPaymentQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var page = Math.Max(query.Page, 1);
        var pageSize = Math.Clamp(query.PageSize, 1, 100);

        var payments = dbContext.Payments.AsNoTracking();
        if (query.Status is { } status)
            payments = payments.Where(payment => payment.Status == status);
        if (query.Purpose is { } purpose)
            payments = payments.Where(payment => payment.Purpose == purpose);
        if (query.FromUtc is { } from)
            payments = payments.Where(payment => payment.CreatedAt >= from);
        if (query.ToUtc is { } to)
            payments = payments.Where(payment => payment.CreatedAt < to);
        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var pattern = SqlLike.Contains(query.Search.Trim());
            payments = payments.Where(payment =>
                EF.Functions.Like(payment.VnpTxnRef, pattern, SqlLike.EscapeCharacter)
                || EF.Functions.Like(payment.PayerUser.Email!, pattern, SqlLike.EscapeCharacter));
        }

        var total = await payments.CountAsync(cancellationToken);
        var items = await payments
            .OrderByDescending(payment => payment.CreatedAt)
            .ThenByDescending(payment => payment.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(payment => new AdminPaymentListItemDto(
                payment.Id,
                payment.CreatedAt,
                payment.PaidAt,
                payment.Status.ToString(),
                payment.Purpose.ToString(),
                payment.Amount,
                payment.VnpTxnRef,
                payment.PayerUser.Email ?? string.Empty,
                payment.CompanyProfileId,
                payment.Company != null ? payment.Company.CompanyName : null,
                payment.CandidateId,
                payment.Candidate != null ? payment.Candidate.FullName : null,
                payment.Candidate != null ? payment.Candidate.UserId : null,
                payment.Plan != null ? payment.Plan.Name : null,
                payment.JobPostingId,
                payment.JobPosting != null ? payment.JobPosting.Title : null,
                payment.VnpResponseCode,
                payment.VnpBankCode,
                payment.VnpTransactionNo,
                payment.Note,
                payment.VnpTxnRef.StartsWith(ManualTxnRefPrefix),
                payment.RefundedAt))
            .ToListAsync(cancellationToken);

        return ServiceResult<PagedResponse<AdminPaymentListItemDto>>.Ok(new PagedResponse<AdminPaymentListItemDto>
        {
            Items = items,
            TotalCount = total,
            Page = page,
            PageSize = pageSize
        });
    }

    // ------------------------------------------------------------------ plans

    public async Task<ServiceResult<IReadOnlyList<AdminPlanDto>>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        var plans = await PlanRows().ToListAsync(cancellationToken);
        return ServiceResult<IReadOnlyList<AdminPlanDto>>.Ok(plans
            .OrderBy(plan => plan.Audience == nameof(PlanAudience.Employer) ? 0 : 1)
            .ThenBy(plan => plan.SortOrder)
            .ThenBy(plan => plan.Price)
            .ToList());
    }

    public async Task<ServiceResult<AdminPlanDto>> UpdatePlanAsync(
        int planId,
        UpdatePlanRequest request,
        CancellationToken cancellationToken = default)
    {
        AdminWriteTransaction.EnsureNone(dbContext);
        ArgumentNullException.ThrowIfNull(request);

        var plan = await dbContext.Plans.FirstOrDefaultAsync(row => row.Id == planId, cancellationToken);
        if (plan is null)
            return ServiceResult<AdminPlanDto>.Fail(ServiceErrorType.NotFound, "Plan not found.");

        var name = request.Name?.Trim() ?? string.Empty;
        var errors = new List<string>();
        if (name.Length is 0 or > 100)
            errors.Add("Name is required and must be at most 100 characters.");
        if (request.Price is < 0 or > 1_000_000_000 || request.Price != decimal.Truncate(request.Price))
            errors.Add("Price must be a whole number of VND between 0 and 1,000,000,000.");
        if (request.JobQuota is < 0 or > 1000)
            errors.Add("Job quota must be between 0 and 1000.");
        if (request.DurationDays is < 0 or > 3650)
            errors.Add("Duration must be between 0 and 3650 days.");
        if (request.SortOrder is < 0 or > 1000)
            errors.Add("Sort order must be between 0 and 1000.");
        if (request.Price > 0 && request.DurationDays == 0)
            errors.Add("A paid plan needs a duration of at least one day.");
        if (plan.Audience == PlanAudience.Candidate && request.DurationDays == 0)
            errors.Add("A candidate plan needs a duration of at least one day.");
        if (plan.Code == Plan.FreeCode)
        {
            if (request.Price != 0)
                errors.Add("The Free plan must stay free.");
            if (!request.IsActive)
                errors.Add("The Free plan cannot be deactivated; every company falls back to it.");
        }

        if (errors.Count > 0)
            return ServiceResult<AdminPlanDto>.Fail(ServiceErrorType.Validation, errors);

        var before = Describe(plan);
        await AdminWriteTransaction.RunAsync(dbContext, async () =>
        {
            plan.Name = name;
            plan.Price = request.Price;
            plan.JobQuota = request.JobQuota;
            plan.DurationDays = request.DurationDays;
            plan.IsActive = request.IsActive;
            plan.SortOrder = request.SortOrder;
            await dbContext.SaveChangesAsync(cancellationToken);

            await auditService.LogAsync(
                AuditActions.PlanUpdate,
                AuditTargetTypes.Plan,
                plan.Id.ToString(CultureInfo.InvariantCulture),
                $"{plan.Code}: {before} -> {Describe(plan)}");
        }, cancellationToken);

        logger.LogInformation("Plan {PlanCode} updated by an administrator.", plan.Code);
        var updated = await PlanRows(planId).FirstAsync(cancellationToken);
        return ServiceResult<AdminPlanDto>.Ok(updated);
    }

    // ------------------------------------------------------------------ manual grants

    public async Task<ServiceResult<AdminGrantResultDto>> GrantCompanyPlanAsync(
        int companyId,
        string planCode,
        string reason,
        CancellationToken cancellationToken = default,
        string? idempotencyKey = null)
    {
        AdminWriteTransaction.EnsureNone(dbContext);
        if (ValidateReason(reason) is { } reasonError)
            return ServiceResult<AdminGrantResultDto>.Fail(ServiceErrorType.Validation, reasonError);
        var adminId = await auditService.GetRequiredAdminIdAsync();
        var trimmedKey = TrimIdempotencyKey(idempotencyKey);
        if (trimmedKey is { Length: > MaxIdempotencyKeyLength })
            return ServiceResult<AdminGrantResultDto>.Fail(ServiceErrorType.Validation, $"The idempotency key must be at most {MaxIdempotencyKeyLength} characters.");
        if (trimmedKey is not null && await FindGrantReplayAsync(trimmedKey, PaymentPurpose.EmployerPlan, companyId, null, null, planCode, null, cancellationToken) is { } replay)
            return replay;

        var company = await dbContext.CompanyProfiles.FirstOrDefaultAsync(row => row.Id == companyId, cancellationToken);
        if (company is null)
            return ServiceResult<AdminGrantResultDto>.Fail(ServiceErrorType.NotFound, "Company not found.");

        var plan = await dbContext.Plans.FirstOrDefaultAsync(
            row => row.Code == planCode && row.Audience == PlanAudience.Employer, cancellationToken);
        if (plan is null || plan.Code == Plan.FreeCode || !plan.IsActive || plan.DurationDays <= 0)
            return ServiceResult<AdminGrantResultDto>.Fail(ServiceErrorType.Validation, "Choose a paid employer plan to grant.");
        if (company.Status != CompanyStatus.Approved || !company.IsActive)
            return ServiceResult<AdminGrantResultDto>.Fail(ServiceErrorType.Conflict, "Only approved, active companies can receive a plan grant.");

        var trimmed = reason.Trim();
        Payment? payment = null;
        DateTime? grantedExpiry = null;
        try
        {
            await AdminWriteTransaction.RunAsync(dbContext, async () =>
            {
                var now = clock.GetUtcNow().UtcDateTime;
                var originalPlanId = company.PlanId;
                var originalExpiry = company.PlanExpiresAt;
                var grant = EntitlementGrants.ComputeEmployerPlan(originalPlanId, originalExpiry, plan, plan.DurationDays, now);
                var updated = grant.StartedAt is { } startedAt
                    ? await dbContext.CompanyProfiles
                        .Where(row => row.Id == company.Id && row.PlanId == originalPlanId && row.PlanExpiresAt == originalExpiry)
                        .ExecuteUpdateAsync(setters => setters
                            .SetProperty(row => row.PlanId, grant.PlanId)
                            .SetProperty(row => row.PlanExpiresAt, grant.ExpiresAt)
                            .SetProperty(row => row.PlanStartedAt, startedAt),
                            cancellationToken)
                    : await dbContext.CompanyProfiles
                        .Where(row => row.Id == company.Id && row.PlanId == originalPlanId && row.PlanExpiresAt == originalExpiry)
                        .ExecuteUpdateAsync(setters => setters
                            .SetProperty(row => row.PlanId, grant.PlanId)
                            .SetProperty(row => row.PlanExpiresAt, grant.ExpiresAt),
                            cancellationToken);
                if (updated == 0)
                {
                    throw new DbUpdateConcurrencyException("Company plan changed concurrently.");
                }

                grantedExpiry = grant.ExpiresAt;
                dbContext.Entry(company).State = EntityState.Detached;
                payment = AddManualPayment(adminId, PaymentPurpose.EmployerPlan, trimmed, now, companyId: company.Id, planId: plan.Id, durationDaysSnapshot: plan.DurationDays, jobQuotaSnapshot: plan.JobQuota, idempotencyKey: trimmedKey);
                await dbContext.SaveChangesAsync(cancellationToken);

                await auditService.LogAsync(
                    AuditActions.BillingGrantPlan,
                    AuditTargetTypes.Company,
                    company.Id.ToString(CultureInfo.InvariantCulture),
                    $"Granted plan {plan.Code} to '{company.CompanyName}' until {Format(grantedExpiry)} (payment #{payment.Id}): {trimmed}");
            }, cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            // A concurrent same-key double-submit loses the entitlement gate first; its winner
            // grant (already committed) is still the correct replay, not a Conflict.
            if (trimmedKey is not null && await FindGrantReplayAsync(trimmedKey, PaymentPurpose.EmployerPlan, companyId, null, null, planCode, null, cancellationToken) is { } racedReplay)
                return racedReplay;
            return ServiceResult<AdminGrantResultDto>.Fail(ServiceErrorType.Conflict, "This company was just changed. Please try again.");
        }
        catch (DbUpdateException) when (trimmedKey is not null)
        {
            // The unique key lost a concurrent double-submit: the winner's grant is the result.
            if (await FindGrantReplayAsync(trimmedKey, PaymentPurpose.EmployerPlan, companyId, null, null, planCode, null, cancellationToken) is { } racedReplay)
                return racedReplay;
            throw;
        }

        return ServiceResult<AdminGrantResultDto>.Ok(new AdminGrantResultDto(payment!.Id, grantedExpiry));
    }

    public async Task<ServiceResult<AdminGrantResultDto>> GrantFeaturedAsync(
        int jobId,
        int days,
        string reason,
        CancellationToken cancellationToken = default,
        string? idempotencyKey = null)
    {
        AdminWriteTransaction.EnsureNone(dbContext);
        if (ValidateReason(reason) is { } reasonError)
            return ServiceResult<AdminGrantResultDto>.Fail(ServiceErrorType.Validation, reasonError);
        if (days is < 1 or > MaxFeaturedDays)
            return ServiceResult<AdminGrantResultDto>.Fail(ServiceErrorType.Validation, $"Days must be between 1 and {MaxFeaturedDays}.");
        var adminId = await auditService.GetRequiredAdminIdAsync();
        var trimmedKey = TrimIdempotencyKey(idempotencyKey);
        if (trimmedKey is { Length: > MaxIdempotencyKeyLength })
            return ServiceResult<AdminGrantResultDto>.Fail(ServiceErrorType.Validation, $"The idempotency key must be at most {MaxIdempotencyKeyLength} characters.");
        if (trimmedKey is not null && await FindGrantReplayAsync(trimmedKey, PaymentPurpose.EmployerFeatured, null, null, jobId, null, days, cancellationToken) is { } replay)
            return replay;

        var job = await dbContext.JobPostings.Include(row => row.Company).FirstOrDefaultAsync(row => row.Id == jobId, cancellationToken);
        if (job is null)
            return ServiceResult<AdminGrantResultDto>.Fail(ServiceErrorType.NotFound, "Job not found.");
        if (job.ModeratedAt is not null)
            return ServiceResult<AdminGrantResultDto>.Fail(ServiceErrorType.Conflict, "This job has been moderated and cannot be featured.");
        if (job.Status != JobStatus.Published)
            return ServiceResult<AdminGrantResultDto>.Fail(ServiceErrorType.Conflict, "Only published jobs can be featured.");
        if (job.ExpiryDate is { } expiry && expiry <= clock.GetUtcNow().UtcDateTime)
            return ServiceResult<AdminGrantResultDto>.Fail(ServiceErrorType.Conflict, "Only active jobs can be featured.");
        if (job.Company.Status != CompanyStatus.Approved)
            return ServiceResult<AdminGrantResultDto>.Fail(ServiceErrorType.Conflict, "Only jobs from approved companies can be featured.");
        if (!job.Company.IsActive)
            return ServiceResult<AdminGrantResultDto>.Fail(ServiceErrorType.Conflict, "This job's company is suspended and cannot be featured.");

        var trimmed = reason.Trim();
        Payment? payment = null;
        DateTime? grantedUntil = null;
        try
        {
            await AdminWriteTransaction.RunAsync(dbContext, async () =>
            {
                var now = clock.GetUtcNow().UtcDateTime;
                var originalUntil = job.FeaturedUntil;
                grantedUntil = EntitlementGrants.ComputeFeatured(originalUntil, days, now);
                var updated = await dbContext.JobPostings
                    .Where(row => row.Id == job.Id && row.FeaturedUntil == originalUntil)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.FeaturedUntil, grantedUntil), cancellationToken);
                if (updated == 0)
                {
                    throw new DbUpdateConcurrencyException("Job changed concurrently.");
                }

                dbContext.Entry(job).State = EntityState.Detached;
                payment = AddManualPayment(adminId, PaymentPurpose.EmployerFeatured, trimmed, now, companyId: job.CompanyProfileId, jobId: job.Id, durationDaysSnapshot: days, idempotencyKey: trimmedKey);
                await dbContext.SaveChangesAsync(cancellationToken);

                await auditService.LogAsync(
                    AuditActions.BillingGrantFeatured,
                    AuditTargetTypes.Job,
                    job.Id.ToString(CultureInfo.InvariantCulture),
                    $"Featured '{job.Title}' at '{job.Company.CompanyName}' for {days} day(s), until {Format(grantedUntil)} (payment #{payment.Id}): {trimmed}");
            }, cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            if (trimmedKey is not null && await FindGrantReplayAsync(trimmedKey, PaymentPurpose.EmployerFeatured, null, null, jobId, null, days, cancellationToken) is { } racedReplay)
                return racedReplay;
            return ServiceResult<AdminGrantResultDto>.Fail(ServiceErrorType.Conflict, "This job was just changed. Please try again.");
        }
        catch (DbUpdateException) when (trimmedKey is not null)
        {
            // The unique key lost a concurrent double-submit: the winner's grant is the result.
            if (await FindGrantReplayAsync(trimmedKey, PaymentPurpose.EmployerFeatured, null, null, jobId, null, days, cancellationToken) is { } racedReplay)
                return racedReplay;
            throw;
        }

        return ServiceResult<AdminGrantResultDto>.Ok(new AdminGrantResultDto(payment!.Id, grantedUntil));
    }

    public async Task<ServiceResult<AdminGrantResultDto>> RevokeFeaturedAsync(
        int jobId,
        string reason,
        CancellationToken cancellationToken = default)
    {
        AdminWriteTransaction.EnsureNone(dbContext);
        if (ValidateReason(reason) is { } reasonError)
            return ServiceResult<AdminGrantResultDto>.Fail(ServiceErrorType.Validation, reasonError);
        await auditService.GetRequiredAdminIdAsync();

        var job = await dbContext.JobPostings.Include(row => row.Company).FirstOrDefaultAsync(row => row.Id == jobId, cancellationToken);
        if (job is null)
            return ServiceResult<AdminGrantResultDto>.Fail(ServiceErrorType.NotFound, "Job not found.");

        var now = clock.GetUtcNow().UtcDateTime;
        if (job.FeaturedUntil is not { } until || until <= now)
            return ServiceResult<AdminGrantResultDto>.Fail(ServiceErrorType.Conflict, "This job is not featured.");

        var trimmed = reason.Trim();
        try
        {
            await AdminWriteTransaction.RunAsync(dbContext, async () =>
            {
                var updated = await dbContext.JobPostings
                    .Where(row => row.Id == jobId && row.FeaturedUntil == until)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.FeaturedUntil, now), cancellationToken);
                if (updated == 0)
                {
                    throw new DbUpdateConcurrencyException("Job changed concurrently.");
                }

                dbContext.Entry(job).State = EntityState.Detached;
                await auditService.LogAsync(
                    AuditActions.BillingRevokeFeatured,
                    AuditTargetTypes.Job,
                    job.Id.ToString(CultureInfo.InvariantCulture),
                    $"Ended the feature of '{job.Title}' at '{job.Company.CompanyName}' (was until {Format(until)}): {trimmed}");
            }, cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            return ServiceResult<AdminGrantResultDto>.Fail(ServiceErrorType.Conflict, "This job was just changed. Please try again.");
        }

        return ServiceResult<AdminGrantResultDto>.Ok(new AdminGrantResultDto(null, now));
    }

    public async Task<ServiceResult<AdminGrantResultDto>> GrantCandidatePremiumAsync(
        string userId,
        string planCode,
        string reason,
        CancellationToken cancellationToken = default,
        string? idempotencyKey = null)
    {
        AdminWriteTransaction.EnsureNone(dbContext);
        if (ValidateReason(reason) is { } reasonError)
            return ServiceResult<AdminGrantResultDto>.Fail(ServiceErrorType.Validation, reasonError);
        var adminId = await auditService.GetRequiredAdminIdAsync();
        var trimmedKey = TrimIdempotencyKey(idempotencyKey);
        if (trimmedKey is { Length: > MaxIdempotencyKeyLength })
            return ServiceResult<AdminGrantResultDto>.Fail(ServiceErrorType.Validation, $"The idempotency key must be at most {MaxIdempotencyKeyLength} characters.");
        if (trimmedKey is not null && await FindGrantReplayAsync(trimmedKey, PaymentPurpose.CandidatePremium, null, userId, null, planCode, null, cancellationToken) is { } replay)
            return replay;

        var candidate = await dbContext.Candidates.Include(row => row.User)
            .FirstOrDefaultAsync(row => row.UserId == userId, cancellationToken);
        if (candidate is null)
            return ServiceResult<AdminGrantResultDto>.Fail(ServiceErrorType.NotFound, "This account has no candidate profile.");
        if (AdminPrivacyService.IsAnonymizedEmail(candidate.User.Email))
            return ServiceResult<AdminGrantResultDto>.Fail(ServiceErrorType.Conflict, "This account's personal data has been erased.");

        var plan = await dbContext.Plans.FirstOrDefaultAsync(
            row => row.Code == planCode && row.Audience == PlanAudience.Candidate, cancellationToken);
        if (plan is null || !plan.IsActive || plan.DurationDays <= 0)
            return ServiceResult<AdminGrantResultDto>.Fail(ServiceErrorType.Validation, "Choose a candidate Premium plan to grant.");

        var trimmed = reason.Trim();
        Payment? payment = null;
        var erasedInTx = false;
        DateTime? grantedUntil = null;
        try
        {
            await AdminWriteTransaction.RunAsync(dbContext, async () =>
            {
                // Candidate row lock first (same touch lock erasure takes): erasure and grant serialize
                // on this row, so the recheck below cannot be overtaken by a committing erasure.
                await dbContext.Candidates
                    .Where(row => row.Id == candidate.Id)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.FullName, row => row.FullName), cancellationToken);

                // Recheck inside the transaction: an erasure committed after the pre-check must win.
                var currentEmail = await dbContext.Users.AsNoTracking()
                    .Where(row => row.Id == userId)
                    .Select(row => row.Email)
                    .FirstOrDefaultAsync(cancellationToken);
                if (AdminPrivacyService.IsAnonymizedEmail(currentEmail))
                {
                    erasedInTx = true;
                    throw new DbUpdateConcurrencyException("Account was erased concurrently.");
                }

                var now = clock.GetUtcNow().UtcDateTime;
                var originalPlanId = candidate.PremiumPlanId;
                var originalUntil = candidate.PremiumUntil;
                var grant = EntitlementGrants.ComputeCandidatePremium(originalUntil, plan.DurationDays, now);
                var updated = grant.StartedAt is { } startedAt
                    ? await dbContext.Candidates
                        .Where(row => row.Id == candidate.Id
                            && row.PremiumPlanId == originalPlanId
                            && row.PremiumUntil == originalUntil)
                        .ExecuteUpdateAsync(setters => setters
                            .SetProperty(row => row.PremiumPlanId, plan.Id)
                            .SetProperty(row => row.PremiumUntil, grant.PremiumUntil)
                            .SetProperty(row => row.BoostUntil, grant.PremiumUntil)
                            .SetProperty(row => row.PremiumStartedAt, startedAt),
                            cancellationToken)
                    : await dbContext.Candidates
                        .Where(row => row.Id == candidate.Id
                            && row.PremiumPlanId == originalPlanId
                            && row.PremiumUntil == originalUntil)
                        .ExecuteUpdateAsync(setters => setters
                            .SetProperty(row => row.PremiumPlanId, plan.Id)
                            .SetProperty(row => row.PremiumUntil, grant.PremiumUntil)
                            .SetProperty(row => row.BoostUntil, grant.PremiumUntil),
                            cancellationToken);
                if (updated == 0)
                {
                    throw new DbUpdateConcurrencyException("Candidate changed concurrently.");
                }

                grantedUntil = grant.PremiumUntil;
                dbContext.Entry(candidate).State = EntityState.Detached;
                payment = AddManualPayment(adminId, PaymentPurpose.CandidatePremium, trimmed, now, candidateId: candidate.Id, planId: plan.Id, durationDaysSnapshot: plan.DurationDays, idempotencyKey: trimmedKey);
                await dbContext.SaveChangesAsync(cancellationToken);

                await auditService.LogAsync(
                    AuditActions.BillingGrantPremium,
                    AuditTargetTypes.User,
                    candidate.UserId,
                    $"Granted {plan.Code} until {Format(grantedUntil)} (payment #{payment.Id}): {trimmed}");
            }, cancellationToken);
        }
        catch (DbUpdateConcurrencyException) when (erasedInTx)
        {
            return ServiceResult<AdminGrantResultDto>.Fail(ServiceErrorType.Conflict, "This account's personal data has been erased.");
        }
        catch (DbUpdateConcurrencyException)
        {
            if (trimmedKey is not null && await FindGrantReplayAsync(trimmedKey, PaymentPurpose.CandidatePremium, null, userId, null, planCode, null, cancellationToken) is { } racedReplay)
                return racedReplay;
            return ServiceResult<AdminGrantResultDto>.Fail(ServiceErrorType.Conflict, "This candidate was just changed. Please try again.");
        }
        catch (DbUpdateException) when (trimmedKey is not null)
        {
            // The unique key lost a concurrent double-submit: the winner's grant is the result.
            if (await FindGrantReplayAsync(trimmedKey, PaymentPurpose.CandidatePremium, null, userId, null, planCode, null, cancellationToken) is { } racedReplay)
                return racedReplay;
            throw;
        }

        return ServiceResult<AdminGrantResultDto>.Ok(new AdminGrantResultDto(payment!.Id, grantedUntil));
    }

    public async Task<ServiceResult<AdminGrantResultDto>> RevokeCompanyPlanAsync(
        int companyId,
        string reason,
        CancellationToken cancellationToken = default)
    {
        AdminWriteTransaction.EnsureNone(dbContext);
        if (ValidateReason(reason) is { } reasonError)
            return ServiceResult<AdminGrantResultDto>.Fail(ServiceErrorType.Validation, reasonError);
        await auditService.GetRequiredAdminIdAsync();

        var company = await dbContext.CompanyProfiles.FirstOrDefaultAsync(row => row.Id == companyId, cancellationToken);
        if (company is null)
            return ServiceResult<AdminGrantResultDto>.Fail(ServiceErrorType.NotFound, "Company not found.");

        var now = clock.GetUtcNow().UtcDateTime;
        if (company.PlanExpiresAt is not { } expiry || expiry <= now)
            return ServiceResult<AdminGrantResultDto>.Fail(ServiceErrorType.Conflict, "This company has no active plan period to revoke.");

        var manual = await LatestManualGrantAsync(PaymentPurpose.EmployerPlan, companyId, null, cancellationToken);
        if (manual is null)
            return ServiceResult<AdminGrantResultDto>.Fail(ServiceErrorType.Conflict, "No manual plan grant to revoke for this company.");
        if (company.PlanId != manual.PlanId)
            return ServiceResult<AdminGrantResultDto>.Fail(ServiceErrorType.Conflict, "This company is no longer on the manually granted plan.");

        // The grant must have contributed to the current period: one from a lapsed period
        // resurrecting here would otherwise shorten a later purchase's period.
        if (manual.PaidAt is not { } manualPaidAt
            || company.PlanStartedAt is not { } periodStartedAt
            || manualPaidAt < periodStartedAt)
            return ServiceResult<AdminGrantResultDto>.Fail(ServiceErrorType.Conflict, "This manual grant did not contribute to the company's current plan period.");

        var plan = manual.PlanId is { } planId
            ? await dbContext.Plans.AsNoTracking().FirstOrDefaultAsync(row => row.Id == planId, cancellationToken)
            : null;
        var durationDays = manual.DurationDaysSnapshot ?? plan?.DurationDays ?? 0;
        if (durationDays <= 0)
            return ServiceResult<AdminGrantResultDto>.Fail(ServiceErrorType.Conflict, "This manual grant has no recorded duration to take back.");

        var trimmed = reason.Trim();
        var originalPlanId = company.PlanId;
        var originalExpiry = company.PlanExpiresAt;
        var newExpiry = EntitlementGrants.RevokedExpiry(originalExpiry, durationDays, now);
        var paymentId = manual.Id;
        try
        {
            await AdminWriteTransaction.RunAsync(dbContext, async () =>
            {
                var updated = await dbContext.CompanyProfiles
                    .Where(row => row.Id == companyId && row.PlanId == originalPlanId && row.PlanExpiresAt == originalExpiry)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.PlanExpiresAt, newExpiry), cancellationToken);
                if (updated == 0)
                {
                    throw new DbUpdateConcurrencyException("Company changed concurrently.");
                }

                dbContext.Entry(company).State = EntityState.Detached;
                manual.Status = PaymentStatus.Revoked;
                await dbContext.SaveChangesAsync(cancellationToken);

                await auditService.LogAsync(
                    AuditActions.BillingRevokePlan,
                    AuditTargetTypes.Company,
                    companyId.ToString(CultureInfo.InvariantCulture),
                    $"Revoked manual plan grant {plan?.Code ?? "?"} from '{company.CompanyName}' (payment #{paymentId}): until {Format(originalExpiry)} -> {Format(newExpiry)}: {trimmed}");
            }, cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            return ServiceResult<AdminGrantResultDto>.Fail(ServiceErrorType.Conflict, "This company was just changed. Please try again.");
        }

        return ServiceResult<AdminGrantResultDto>.Ok(new AdminGrantResultDto(paymentId, newExpiry));
    }

    public async Task<ServiceResult<AdminGrantResultDto>> RevokeCandidatePremiumAsync(
        string userId,
        string reason,
        CancellationToken cancellationToken = default)
    {
        AdminWriteTransaction.EnsureNone(dbContext);
        if (ValidateReason(reason) is { } reasonError)
            return ServiceResult<AdminGrantResultDto>.Fail(ServiceErrorType.Validation, reasonError);
        await auditService.GetRequiredAdminIdAsync();

        var candidate = await dbContext.Candidates.FirstOrDefaultAsync(row => row.UserId == userId, cancellationToken);
        if (candidate is null)
            return ServiceResult<AdminGrantResultDto>.Fail(ServiceErrorType.NotFound, "This account has no candidate profile.");

        var now = clock.GetUtcNow().UtcDateTime;
        if (candidate.PremiumUntil is not { } until || until <= now)
            return ServiceResult<AdminGrantResultDto>.Fail(ServiceErrorType.Conflict, "This candidate has no active Premium period to revoke.");

        var manual = await LatestManualGrantAsync(PaymentPurpose.CandidatePremium, null, candidate.Id, cancellationToken);
        if (manual is null)
            return ServiceResult<AdminGrantResultDto>.Fail(ServiceErrorType.Conflict, "No manual Premium grant to revoke for this candidate.");
        if (candidate.PremiumPlanId != manual.PlanId)
            return ServiceResult<AdminGrantResultDto>.Fail(ServiceErrorType.Conflict, "This candidate is no longer on the manually granted Premium plan.");

        // Same contribution guard as plan revoke: no resurrecting a lapsed manual period.
        if (manual.PaidAt is not { } manualPaidAt
            || candidate.PremiumStartedAt is not { } periodStartedAt
            || manualPaidAt < periodStartedAt)
            return ServiceResult<AdminGrantResultDto>.Fail(ServiceErrorType.Conflict, "This manual grant did not contribute to the candidate's current Premium period.");

        var plan = manual.PlanId is { } planId
            ? await dbContext.Plans.AsNoTracking().FirstOrDefaultAsync(row => row.Id == planId, cancellationToken)
            : null;
        var durationDays = manual.DurationDaysSnapshot ?? plan?.DurationDays ?? 0;
        if (durationDays <= 0)
            return ServiceResult<AdminGrantResultDto>.Fail(ServiceErrorType.Conflict, "This manual grant has no recorded duration to take back.");

        var trimmed = reason.Trim();
        var originalPlanId = candidate.PremiumPlanId;
        var originalUntil = candidate.PremiumUntil;
        var newUntil = EntitlementGrants.RevokedExpiry(originalUntil, durationDays, now);
        var paymentId = manual.Id;
        try
        {
            await AdminWriteTransaction.RunAsync(dbContext, async () =>
            {
                var updated = await dbContext.Candidates
                    .Where(row => row.Id == candidate.Id
                        && row.PremiumPlanId == originalPlanId
                        && row.PremiumUntil == originalUntil)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(row => row.PremiumUntil, newUntil)
                        .SetProperty(row => row.BoostUntil, newUntil),
                        cancellationToken);
                if (updated == 0)
                {
                    throw new DbUpdateConcurrencyException("Candidate changed concurrently.");
                }

                dbContext.Entry(candidate).State = EntityState.Detached;
                manual.Status = PaymentStatus.Revoked;
                await dbContext.SaveChangesAsync(cancellationToken);

                await auditService.LogAsync(
                    AuditActions.BillingRevokePremium,
                    AuditTargetTypes.User,
                    candidate.UserId,
                    $"Revoked manual Premium grant {plan?.Code ?? "?"} from '{candidate.FullName}' (payment #{paymentId}): until {Format(originalUntil)} -> {Format(newUntil)}: {trimmed}");
            }, cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            return ServiceResult<AdminGrantResultDto>.Fail(ServiceErrorType.Conflict, "This candidate was just changed. Please try again.");
        }

        return ServiceResult<AdminGrantResultDto>.Ok(new AdminGrantResultDto(paymentId, newUntil));
    }

    // ------------------------------------------------------------------ refunds

    public async Task<ServiceResult<AdminRefundResultDto>> RefundPaymentAsync(
        int paymentId,
        string reason,
        CancellationToken cancellationToken = default)
    {
        AdminWriteTransaction.EnsureNone(dbContext);
        if (ValidateReason(reason) is { } reasonError)
            return ServiceResult<AdminRefundResultDto>.Fail(ServiceErrorType.Validation, reasonError);
        var adminId = await auditService.GetRequiredAdminIdAsync();

        var payment = await dbContext.Payments
            .Include(row => row.Plan)
            .FirstOrDefaultAsync(row => row.Id == paymentId, cancellationToken);
        if (payment is null)
            return ServiceResult<AdminRefundResultDto>.Fail(ServiceErrorType.NotFound, "Payment not found.");
        if (payment.VnpTxnRef.StartsWith(ManualTxnRefPrefix, StringComparison.Ordinal) || payment.Amount <= 0)
            return ServiceResult<AdminRefundResultDto>.Fail(ServiceErrorType.Conflict, "Manual grants were never paid through VNPay, so there is nothing to refund.");
        if (payment.Status == PaymentStatus.Refunded)
            return ServiceResult<AdminRefundResultDto>.Fail(ServiceErrorType.Conflict, "This payment was already refunded.");
        var resumingRefund = payment.Status == PaymentStatus.Refunding;
        if (!resumingRefund && payment.Status != PaymentStatus.Paid)
            return ServiceResult<AdminRefundResultDto>.Fail(ServiceErrorType.Conflict, "Only paid payments can be refunded.");
        if (string.IsNullOrWhiteSpace(payment.VnpTransactionNo))
            return ServiceResult<AdminRefundResultDto>.Fail(ServiceErrorType.Conflict, "VNPay never reported a transaction number for this payment; refund it in the VNPay merchant portal.");
        if (!vnPay.IsConfigured)
            return ServiceResult<AdminRefundResultDto>.Fail(ServiceErrorType.Conflict, "Online payment is not configured, so VNPay cannot be asked for a refund.");

        var now = clock.GetUtcNow();

        if (resumingRefund)
        {
            // Resume after a crash/timeout: the claim and its RequestId were persisted before
            // the original gateway call, so re-send with that same id (VNPay dedupes by it).
            if (string.IsNullOrWhiteSpace(payment.VnpRefundRequestId))
            {
                var requestId = Guid.NewGuid().ToString("N");
                payment.VnpRefundRequestId = requestId;
                try
                {
                    await dbContext.SaveChangesAsync(cancellationToken);
                }
                catch (DbUpdateConcurrencyException)
                {
                    dbContext.ChangeTracker.Clear();
                    var reloaded = await dbContext.Payments
                        .Include(row => row.Plan)
                        .FirstOrDefaultAsync(row => row.Id == payment.Id, cancellationToken);
                    if (reloaded is null || reloaded.Status != PaymentStatus.Refunding)
                    {
                        return ServiceResult<AdminRefundResultDto>.Fail(ServiceErrorType.Conflict, "This payment is already being refunded.");
                    }

                    payment = reloaded;
                    if (string.IsNullOrWhiteSpace(payment.VnpRefundRequestId))
                    {
                        payment.VnpRefundRequestId = requestId;
                        try
                        {
                            await dbContext.SaveChangesAsync(cancellationToken);
                        }
                        catch (DbUpdateConcurrencyException)
                        {
                            dbContext.ChangeTracker.Clear();
                            return ServiceResult<AdminRefundResultDto>.Fail(ServiceErrorType.Conflict, "This payment is already being refunded.");
                        }
                    }
                }
            }
        }
        else
        {
            // Claim the payment before calling VNPay: the Status token makes only one caller win,
            // and the persisted request id lets a retry be deduped by VNPay.
            if (string.IsNullOrWhiteSpace(payment.VnpRefundRequestId))
            {
                payment.VnpRefundRequestId = Guid.NewGuid().ToString("N");
            }

            payment.Status = PaymentStatus.Refunding;
            try
            {
                await dbContext.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateConcurrencyException)
            {
                dbContext.ChangeTracker.Clear();
                return ServiceResult<AdminRefundResultDto>.Fail(ServiceErrorType.Conflict, "This payment is already being refunded.");
            }
        }

        DateTime? refundLeaseExpiry = null;
        if (resumingRefund)
        {
            refundLeaseExpiry = await PaymentRefundLease.TryAcquireAsync(
                dbContext, payment.Id, clock.GetUtcNow().UtcDateTime, cancellationToken);
            if (refundLeaseExpiry is null)
            {
                return ServiceResult<AdminRefundResultDto>.Fail(ServiceErrorType.Conflict, "This payment is already being refunded.");
            }
        }

        try
        {
        async Task RevertClaimAsync()
        {
            payment.Status = PaymentStatus.Paid;
            try
            {
                await dbContext.SaveChangesAsync(cancellationToken);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Could not release the refund claim for {TxnRef}; it stays Refunding for reconciliation.", payment.VnpTxnRef);
            }
        }

        // Prorate against the entitlement still in force. The NotMapped value is
        // recomputed on every attempt (including a resumed refund) and never saved.
        payment.RefundAmount = await ProratedRefundAmountAsync(payment, now.UtcDateTime, cancellationToken);

        VnPayRefundResult gateway;
        try
        {
            gateway = await vnPay.RefundAsync(payment, adminId, now, cancellationToken);
        }
        catch (HttpRequestException ex) when (ex.StatusCode is { } status)
        {
            // A 5xx can arrive after VNPay recorded the refund: ambiguous, stays Refunding
            // and is resolved by resuming with the same RequestId.
            logger.LogError(ex, "VNPay answered the refund request for {TxnRef} with HTTP {Status}.", payment.VnpTxnRef, (int)status);
            return ServiceResult<AdminRefundResultDto>.Fail(ServiceErrorType.Conflict,
                $"VNPay answered with an error (HTTP {(int)status}), so the refund was not confirmed. Resume the refund to reconcile it.");
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException
            || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            // Ambiguous: VNPay may have recorded the refund. Stay Refunding for reconciliation.
            logger.LogError(ex, "VNPay refund request for {TxnRef} failed before a usable answer arrived.", payment.VnpTxnRef);
            return ServiceResult<AdminRefundResultDto>.Fail(ServiceErrorType.Conflict,
                "VNPay could not be reached. Check the VNPay merchant portal before trying again: the refund may still have been recorded there.");
        }

        if (!gateway.IsSuccess)
        {
            logger.LogWarning(
                "VNPay refused the refund of {TxnRef}: {ResponseCode} {Message} (signature valid: {Valid}).",
                payment.VnpTxnRef, gateway.ResponseCode, gateway.Message, gateway.IsValidSignature);
            if (gateway.IsValidSignature)
            {
                await RevertClaimAsync();
            }

            return ServiceResult<AdminRefundResultDto>.Fail(ServiceErrorType.Conflict, RefundFailureMessage(gateway));
        }

        var trimmed = reason.Trim();
        var nowUtc = now.UtcDateTime;
        DateTime? expiresAt = null;
        var recorded = false;
        for (var attempt = 0; attempt < 2 && !recorded; attempt++)
        {
            try
            {
                await AdminWriteTransaction.RunAsync(dbContext, async () =>
                {
                    payment.Status = PaymentStatus.Refunded;
                    payment.RefundedAt = nowUtc;
                    payment.VnpRefundTransactionNo = gateway.TransactionNo is { Length: > 50 } no ? no[..50] : gateway.TransactionNo;
                    var (revoked, expiry) = await RevokeEntitlementAsync(payment, nowUtc, cancellationToken);
                    expiresAt = expiry;
                    await dbContext.SaveChangesAsync(cancellationToken);

                    await auditService.LogAsync(
                        AuditActions.BillingRefund,
                        AuditTargetTypes.Payment,
                        payment.Id.ToString(CultureInfo.InvariantCulture),
                        string.Create(CultureInfo.InvariantCulture,
                            $"Refunded {(payment.RefundAmount ?? payment.Amount):N0} VND (paid {payment.Amount:N0}) for {payment.VnpTxnRef} ({payment.Purpose}), VNPay refund #{payment.VnpRefundTransactionNo ?? "?"}; {revoked}: {trimmed}"));
                }, cancellationToken);
                recorded = true;
            }
            catch (DbUpdateConcurrencyException) when (attempt == 0)
            {
                // Gateway already refunded: reload and retry only the recording, never the call.
                dbContext.ChangeTracker.Clear();
                var reloaded = await dbContext.Payments
                    .Include(row => row.Plan)
                    .FirstOrDefaultAsync(row => row.Id == payment.Id, cancellationToken);
                if (reloaded is null || reloaded.Status != PaymentStatus.Refunding)
                {
                    break;
                }

                payment = reloaded;
            }
            catch (Exception ex)
            {
                logger.LogCritical(ex,
                    "VNPay refunded {TxnRef} (refund #{RefundNo}) but HotJob could not record it. The payment stays Refunding and can be resumed.",
                    payment.VnpTxnRef, gateway.TransactionNo);
                return ServiceResult<AdminRefundResultDto>.Fail(ServiceErrorType.Conflict,
                    "VNPay refunded this payment, but recording it failed. Resume the refund from the payments list to finish recording it.");
            }
        }

        if (!recorded)
        {
            logger.LogCritical(
                "VNPay refunded {TxnRef} (refund #{RefundNo}) but HotJob could not record it after a retry. The payment stays Refunding and can be resumed.",
                payment.VnpTxnRef, gateway.TransactionNo);
            return ServiceResult<AdminRefundResultDto>.Fail(ServiceErrorType.Conflict,
                "VNPay refunded this payment, but recording it failed. Resume the refund from the payments list to finish recording it.");
        }

        logger.LogInformation("Payment {TxnRef} refunded through VNPay by an administrator.", payment.VnpTxnRef);
        return ServiceResult<AdminRefundResultDto>.Ok(
            new AdminRefundResultDto(payment.Id, nowUtc, payment.VnpRefundTransactionNo, expiresAt));
        }
        finally
        {
            if (refundLeaseExpiry is { } leaseExpiry)
            {
                await PaymentRefundLease.ReleaseAsync(dbContext, payment.Id, leaseExpiry, cancellationToken);
            }
        }
    }

    /// <summary>Takes back what the payment granted and describes it for the audit log.</summary>
    private async Task<(string Description, DateTime? ExpiresAt)> RevokeEntitlementAsync(
        Payment payment,
        DateTime now,
        CancellationToken cancellationToken)
    {
        switch (payment.Purpose)
        {
            case PaymentPurpose.EmployerPlan when payment.Plan is { } plan && payment.CompanyProfileId is { } companyId:
            {
                var company = await dbContext.CompanyProfiles.FirstOrDefaultAsync(row => row.Id == companyId, cancellationToken);
                if (company is null)
                    return ("company no longer exists", null);
                if (company.PlanId != plan.Id)
                    return ($"company has since changed plan, nothing to take back from {plan.Code}", company.PlanExpiresAt);
                var durationDays = payment.DurationDaysSnapshot ?? plan.DurationDays;
                if (durationDays <= 0)
                    return ($"plan {plan.Code} now until {Format(company.PlanExpiresAt)}", company.PlanExpiresAt);
                var originalPlanId = company.PlanId;
                var originalExpiry = company.PlanExpiresAt;
                var newExpiry = EntitlementGrants.RevokedExpiry(originalExpiry, durationDays, now);
                var updated = await dbContext.CompanyProfiles
                    .Where(row => row.Id == companyId && row.PlanId == originalPlanId && row.PlanExpiresAt == originalExpiry)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.PlanExpiresAt, newExpiry), cancellationToken);
                if (updated == 0)
                    throw new DbUpdateConcurrencyException("Company changed concurrently during refund revoke.");
                dbContext.Entry(company).State = EntityState.Detached;
                return ($"plan {plan.Code} now until {Format(newExpiry)}", newExpiry);
            }
            case PaymentPurpose.EmployerFeatured when payment.JobPostingId is { } jobId:
            {
                var job = await dbContext.JobPostings.FirstOrDefaultAsync(row => row.Id == jobId, cancellationToken);
                if (job is null)
                    return ("job no longer exists", null);
                var durationDays = payment.DurationDaysSnapshot ?? billingOptions.Value.FeaturedDays;
                var originalUntil = job.FeaturedUntil;
                var newUntil = EntitlementGrants.RevokedExpiry(originalUntil, durationDays, now);
                var updated = await dbContext.JobPostings
                    .Where(row => row.Id == jobId && row.FeaturedUntil == originalUntil)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.FeaturedUntil, newUntil), cancellationToken);
                if (updated == 0)
                    throw new DbUpdateConcurrencyException("Job changed concurrently during refund revoke.");
                dbContext.Entry(job).State = EntityState.Detached;
                return ($"job #{job.Id} featured until {Format(newUntil)}", newUntil);
            }
            case PaymentPurpose.CandidatePremium when payment.Plan is { } plan && payment.CandidateId is { } candidateId:
            {
                var candidate = await dbContext.Candidates.FirstOrDefaultAsync(row => row.Id == candidateId, cancellationToken);
                if (candidate is null)
                    return ("candidate no longer exists", null);
                var durationDays = payment.DurationDaysSnapshot ?? plan.DurationDays;
                if (candidate.PremiumUntil is null || durationDays <= 0)
                    return ($"Premium now until {Format(candidate.PremiumUntil)}", candidate.PremiumUntil);
                var originalPlanId = candidate.PremiumPlanId;
                var originalUntil = candidate.PremiumUntil;
                var newUntil = EntitlementGrants.RevokedExpiry(originalUntil, durationDays, now);
                var updated = await dbContext.Candidates
                    .Where(row => row.Id == candidateId
                        && row.PremiumPlanId == originalPlanId
                        && row.PremiumUntil == originalUntil)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(row => row.PremiumUntil, newUntil)
                        .SetProperty(row => row.BoostUntil, newUntil),
                        cancellationToken);
                if (updated == 0)
                    throw new DbUpdateConcurrencyException("Candidate changed concurrently during refund revoke.");
                dbContext.Entry(candidate).State = EntityState.Detached;
                return ($"Premium now until {Format(newUntil)}", newUntil);
            }
            default:
                return ("nothing to take back", null);
        }
    }

    private static string RefundFailureMessage(VnPayRefundResult gateway)
    {
        if (gateway.ResponseCode == "00")
            return "VNPay answered, but the response signature did not verify. Check the VNPay merchant portal before trying again.";

        var reason = gateway.ResponseCode switch
        {
            "02" => "the merchant code is invalid",
            "03" => "the request was malformed",
            "91" => "VNPay could not find the original transaction",
            "94" => "a refund for this payment is already being processed",
            "95" => "the original transaction did not succeed at VNPay",
            "97" => "the request checksum was rejected (check the hash secret)",
            _ => gateway.Message ?? "unknown error"
        };
        return $"VNPay refused the refund ({gateway.ResponseCode ?? "no code"}): {reason}.";
    }

    // ------------------------------------------------------------------ helpers

    private static string? TrimIdempotencyKey(string? idempotencyKey) =>
        string.IsNullOrWhiteSpace(idempotencyKey) ? null : idempotencyKey.Trim();

    private Task<Payment?> FindManualGrantByKeyAsync(string idempotencyKey, CancellationToken cancellationToken) =>
        dbContext.Payments.AsNoTracking()
            .FirstOrDefaultAsync(payment => payment.ManualGrantIdempotencyKey == idempotencyKey, cancellationToken);

    /// <summary>
    /// Replay for a supplied idempotency key, or null when the key is unused. A stored grant only
    /// replays when it matches this request's purpose, target and plan and is still Paid; a key
    /// reused across operations or targets is a Conflict, never another grant's result.
    /// </summary>
    private async Task<ServiceResult<AdminGrantResultDto>?> FindGrantReplayAsync(
        string key,
        PaymentPurpose purpose,
        int? companyId,
        string? candidateUserId,
        int? jobId,
        string? planCode,
        int? featuredDays,
        CancellationToken cancellationToken)
    {
        var existing = await FindManualGrantByKeyAsync(key, cancellationToken);
        if (existing is null)
        {
            return null;
        }

        int? resolvedPlanId = planCode is null
            ? null
            : await dbContext.Plans.AsNoTracking()
                .Where(row => row.Code == planCode).Select(row => (int?)row.Id)
                .FirstOrDefaultAsync(cancellationToken);
        int? resolvedCandidateId = purpose == PaymentPurpose.CandidatePremium && candidateUserId is not null
            ? await dbContext.Candidates.AsNoTracking()
                .Where(row => row.UserId == candidateUserId).Select(row => (int?)row.Id)
                .FirstOrDefaultAsync(cancellationToken)
            : null;

        var matches = existing.Status == PaymentStatus.Paid
            && existing.Purpose == purpose
            && purpose switch
            {
                PaymentPurpose.EmployerPlan => existing.CompanyProfileId == companyId && existing.PlanId == resolvedPlanId,
                PaymentPurpose.CandidatePremium => existing.CandidateId == resolvedCandidateId && existing.PlanId == resolvedPlanId,
                PaymentPurpose.EmployerFeatured => existing.JobPostingId == jobId && existing.DurationDaysSnapshot == featuredDays,
                _ => false
            };

        return matches
            ? ServiceResult<AdminGrantResultDto>.Ok(await ExistingGrantResultAsync(existing, cancellationToken))
            : ServiceResult<AdminGrantResultDto>.Fail(ServiceErrorType.Conflict, "This idempotency key was already used for a different grant.");
    }

    /// <summary>Result replayed for an idempotent retry: the winner payment and the entitlement's current expiry.</summary>
    private async Task<AdminGrantResultDto> ExistingGrantResultAsync(Payment existing, CancellationToken cancellationToken)
    {
        DateTime? expiresAt = null;
        if (existing.Purpose == PaymentPurpose.EmployerPlan && existing.CompanyProfileId is { } companyId)
        {
            expiresAt = await dbContext.CompanyProfiles.AsNoTracking()
                .Where(row => row.Id == companyId).Select(row => row.PlanExpiresAt)
                .FirstOrDefaultAsync(cancellationToken);
        }
        else if (existing.Purpose == PaymentPurpose.CandidatePremium && existing.CandidateId is { } candidateId)
        {
            expiresAt = await dbContext.Candidates.AsNoTracking()
                .Where(row => row.Id == candidateId).Select(row => row.PremiumUntil)
                .FirstOrDefaultAsync(cancellationToken);
        }
        else if (existing.Purpose == PaymentPurpose.EmployerFeatured && existing.JobPostingId is { } jobId)
        {
            expiresAt = await dbContext.JobPostings.AsNoTracking()
                .Where(row => row.Id == jobId).Select(row => row.FeaturedUntil)
                .FirstOrDefaultAsync(cancellationToken);
        }

        return new AdminGrantResultDto(existing.Id, expiresAt);
    }

    /// <summary>Latest still-Paid manual grant payment for a company or candidate (tracked, for revoking).</summary>
    private Task<Payment?> LatestManualGrantAsync(
        PaymentPurpose purpose, int? companyId, int? candidateId, CancellationToken cancellationToken) =>
        dbContext.Payments
            .Where(payment => payment.Purpose == purpose
                && payment.CompanyProfileId == companyId
                && payment.CandidateId == candidateId
                && payment.Status == PaymentStatus.Paid
                && payment.Amount == 0
                && payment.VnpTxnRef.StartsWith(ManualTxnRefPrefix))
            .OrderByDescending(payment => payment.PaidAt ?? payment.CreatedAt)
            .ThenByDescending(payment => payment.Id)
            .FirstOrDefaultAsync(cancellationToken);

    /// <summary>Refund only the unused part of a purchased entitlement.</summary>
    private async Task<decimal> ProratedRefundAmountAsync(
        Payment payment,
        DateTime now,
        CancellationToken cancellationToken)
    {
        switch (payment.Purpose)
        {
            case PaymentPurpose.EmployerPlan when payment.CompanyProfileId is { } companyId:
            {
                var expiry = await dbContext.CompanyProfiles
                    .AsNoTracking()
                    .Where(row => row.Id == companyId)
                    .Select(row => (DateTime?)row.PlanExpiresAt)
                    .FirstOrDefaultAsync(cancellationToken);
                var days = payment.DurationDaysSnapshot ?? payment.Plan?.DurationDays ?? 0;
                return EntitlementGrants.ProratedRefundAmount(payment.Amount, expiry, days, now);
            }
            case PaymentPurpose.EmployerFeatured when payment.JobPostingId is { } jobId:
            {
                var expiry = await dbContext.JobPostings
                    .AsNoTracking()
                    .Where(row => row.Id == jobId)
                    .Select(row => (DateTime?)row.FeaturedUntil)
                    .FirstOrDefaultAsync(cancellationToken);
                var days = payment.DurationDaysSnapshot ?? billingOptions.Value.FeaturedDays;
                return EntitlementGrants.ProratedRefundAmount(payment.Amount, expiry, days, now);
            }
            case PaymentPurpose.CandidatePremium when payment.CandidateId is { } candidateId:
            {
                var expiry = await dbContext.Candidates
                    .AsNoTracking()
                    .Where(row => row.Id == candidateId)
                    .Select(row => (DateTime?)row.PremiumUntil)
                    .FirstOrDefaultAsync(cancellationToken);
                var days = payment.DurationDaysSnapshot ?? payment.Plan?.DurationDays ?? 0;
                return EntitlementGrants.ProratedRefundAmount(payment.Amount, expiry, days, now);
            }
            default:
                return payment.Amount;
        }
    }

    /// <summary>
    /// Zero-amount Paid payment so the grant shows in payment history next to purchases, while
    /// revenue (sum of Amount) is unaffected.
    /// </summary>
    private Payment AddManualPayment(
        string adminId,
        PaymentPurpose purpose,
        string reason,
        DateTime now,
        int? companyId = null,
        int? candidateId = null,
        int? planId = null,
        int? jobId = null,
        int? durationDaysSnapshot = null,
        int? jobQuotaSnapshot = null,
        string? idempotencyKey = null)
    {
        var payment = new Payment
        {
            PayerUserId = adminId,
            CompanyProfileId = companyId,
            CandidateId = candidateId,
            PlanId = planId,
            JobPostingId = jobId,
            Purpose = purpose,
            Amount = 0,
            DurationDaysSnapshot = durationDaysSnapshot,
            JobQuotaSnapshot = jobQuotaSnapshot,
            ManualGrantIdempotencyKey = idempotencyKey,
            Status = PaymentStatus.Paid,
            CreatedAt = now,
            PaidAt = now,
            VnpTxnRef = string.Create(CultureInfo.InvariantCulture, $"{ManualTxnRefPrefix}{now:yyMMddHHmmss}{Guid.NewGuid():N}"),
            Note = ManualGrantNotePrefix + reason
        };
        dbContext.Payments.Add(payment);
        return payment;
    }

    private IQueryable<AdminPlanDto> PlanRows(int? planId = null) =>
        dbContext.Plans.AsNoTracking()
            .Where(plan => planId == null || plan.Id == planId)
            .Select(plan => new AdminPlanDto(
            plan.Id,
            plan.Code,
            plan.Audience.ToString(),
            plan.Name,
            plan.Price,
            plan.JobQuota,
            plan.DurationDays,
            plan.IsActive,
            plan.SortOrder,
            dbContext.Payments.Count(payment => payment.PlanId == plan.Id && payment.Status == PaymentStatus.Paid && payment.Amount > 0)));

    private static string? ValidateReason(string? reason)
    {
        var trimmed = reason?.Trim();
        if (string.IsNullOrEmpty(trimmed))
            return "A reason is required.";
        return trimmed.Length > MaxReasonLength ? $"The reason must be at most {MaxReasonLength} characters." : null;
    }

    private static string Describe(Plan plan) => string.Create(
        CultureInfo.InvariantCulture,
        $"name '{plan.Name}', price {plan.Price:0}, quota {plan.JobQuota}, {plan.DurationDays} days, {(plan.IsActive ? "active" : "inactive")}, order {plan.SortOrder}");

    private static string Format(DateTime? value) =>
        value?.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture) ?? "no expiry";
}
