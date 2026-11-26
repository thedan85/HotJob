using System.Globalization;
using hotjob.Data;
using hotjob.DTOs.Admin;
using hotjob.DTOs.Common;
using hotjob.Models.Admin;
using hotjob.Models.Billing;
using hotjob.Models.Job;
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
        int companyId, string planCode, string reason, CancellationToken cancellationToken = default);

    /// <summary>Features an active job for <paramref name="days"/> days, extending a running window.</summary>
    Task<ServiceResult<AdminGrantResultDto>> GrantFeaturedAsync(
        int jobId, int days, string reason, CancellationToken cancellationToken = default);

    /// <summary>Ends a running feature window now.</summary>
    Task<ServiceResult<AdminGrantResultDto>> RevokeFeaturedAsync(
        int jobId, string reason, CancellationToken cancellationToken = default);

    /// <summary>Gives the candidate one period of a Premium plan, stacking exactly like a VNPay purchase.</summary>
    Task<ServiceResult<AdminGrantResultDto>> GrantCandidatePremiumAsync(
        string userId, string planCode, string reason, CancellationToken cancellationToken = default);
}

public sealed class AdminBillingService(
    ApplicationDbContext dbContext,
    IAdminAuditService auditService,
    IOptions<BillingOptions> billingOptions,
    ILogger<AdminBillingService> logger,
    TimeProvider? timeProvider = null) : IAdminBillingService
{
    public const string ManualGrantNotePrefix = "Manual admin grant: ";
    private const string ManualTxnRefPrefix = "MANUAL-";
    private const int MaxReasonLength = 300;
    private const int MaxFeaturedDays = 365;
    private const string LikeEscape = "\\";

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
            var pattern = LikePattern(query.Search);
            payments = payments.Where(payment =>
                EF.Functions.Like(payment.VnpTxnRef, pattern, LikeEscape)
                || EF.Functions.Like(payment.PayerUser.Email!, pattern, LikeEscape));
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
                payment.VnpTxnRef.StartsWith(ManualTxnRefPrefix)))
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
        CancellationToken cancellationToken = default)
    {
        AdminWriteTransaction.EnsureNone(dbContext);
        if (ValidateReason(reason) is { } reasonError)
            return ServiceResult<AdminGrantResultDto>.Fail(ServiceErrorType.Validation, reasonError);
        var adminId = await auditService.GetRequiredAdminIdAsync();

        var company = await dbContext.CompanyProfiles.FirstOrDefaultAsync(row => row.Id == companyId, cancellationToken);
        if (company is null)
            return ServiceResult<AdminGrantResultDto>.Fail(ServiceErrorType.NotFound, "Company not found.");

        var plan = await dbContext.Plans.FirstOrDefaultAsync(
            row => row.Code == planCode && row.Audience == PlanAudience.Employer, cancellationToken);
        if (plan is null || plan.Code == Plan.FreeCode)
            return ServiceResult<AdminGrantResultDto>.Fail(ServiceErrorType.Validation, "Choose a paid employer plan to grant.");

        var trimmed = reason.Trim();
        Payment? payment = null;
        await AdminWriteTransaction.RunAsync(dbContext, async () =>
        {
            var now = clock.GetUtcNow().UtcDateTime;
            EntitlementGrants.ApplyEmployerPlan(company, plan, now);
            payment = AddManualPayment(adminId, PaymentPurpose.EmployerPlan, trimmed, now, companyId: company.Id, planId: plan.Id);
            await dbContext.SaveChangesAsync(cancellationToken);

            await auditService.LogAsync(
                AuditActions.BillingGrantPlan,
                AuditTargetTypes.Company,
                company.Id.ToString(CultureInfo.InvariantCulture),
                $"Granted plan {plan.Code} to '{company.CompanyName}' until {Format(company.PlanExpiresAt)} (payment #{payment.Id}): {trimmed}");
        }, cancellationToken);

        return ServiceResult<AdminGrantResultDto>.Ok(new AdminGrantResultDto(payment!.Id, company.PlanExpiresAt));
    }

    public async Task<ServiceResult<AdminGrantResultDto>> GrantFeaturedAsync(
        int jobId,
        int days,
        string reason,
        CancellationToken cancellationToken = default)
    {
        AdminWriteTransaction.EnsureNone(dbContext);
        if (ValidateReason(reason) is { } reasonError)
            return ServiceResult<AdminGrantResultDto>.Fail(ServiceErrorType.Validation, reasonError);
        if (days is < 1 or > MaxFeaturedDays)
            return ServiceResult<AdminGrantResultDto>.Fail(ServiceErrorType.Validation, $"Days must be between 1 and {MaxFeaturedDays}.");
        var adminId = await auditService.GetRequiredAdminIdAsync();

        var job = await dbContext.JobPostings.Include(row => row.Company).FirstOrDefaultAsync(row => row.Id == jobId, cancellationToken);
        if (job is null)
            return ServiceResult<AdminGrantResultDto>.Fail(ServiceErrorType.NotFound, "Job not found.");
        if (job.ModeratedAt is not null
            || job.Status is not (JobStatus.Draft or JobStatus.PendingApproval or JobStatus.Approved or JobStatus.Published))
        {
            return ServiceResult<AdminGrantResultDto>.Fail(ServiceErrorType.Conflict, "Only active jobs can be featured.");
        }

        var trimmed = reason.Trim();
        Payment? payment = null;
        await AdminWriteTransaction.RunAsync(dbContext, async () =>
        {
            var now = clock.GetUtcNow().UtcDateTime;
            EntitlementGrants.ApplyFeatured(job, days, now);
            payment = AddManualPayment(adminId, PaymentPurpose.EmployerFeatured, trimmed, now, companyId: job.CompanyProfileId, jobId: job.Id);
            await dbContext.SaveChangesAsync(cancellationToken);

            await auditService.LogAsync(
                AuditActions.BillingGrantFeatured,
                AuditTargetTypes.Job,
                job.Id.ToString(CultureInfo.InvariantCulture),
                $"Featured '{job.Title}' at '{job.Company.CompanyName}' for {days} day(s), until {Format(job.FeaturedUntil)} (payment #{payment.Id}): {trimmed}");
        }, cancellationToken);

        return ServiceResult<AdminGrantResultDto>.Ok(new AdminGrantResultDto(payment!.Id, job.FeaturedUntil));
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
        await AdminWriteTransaction.RunAsync(dbContext, async () =>
        {
            job.FeaturedUntil = now;
            await dbContext.SaveChangesAsync(cancellationToken);

            await auditService.LogAsync(
                AuditActions.BillingRevokeFeatured,
                AuditTargetTypes.Job,
                job.Id.ToString(CultureInfo.InvariantCulture),
                $"Ended the feature of '{job.Title}' at '{job.Company.CompanyName}' (was until {Format(until)}): {trimmed}");
        }, cancellationToken);

        return ServiceResult<AdminGrantResultDto>.Ok(new AdminGrantResultDto(null, job.FeaturedUntil));
    }

    public async Task<ServiceResult<AdminGrantResultDto>> GrantCandidatePremiumAsync(
        string userId,
        string planCode,
        string reason,
        CancellationToken cancellationToken = default)
    {
        AdminWriteTransaction.EnsureNone(dbContext);
        if (ValidateReason(reason) is { } reasonError)
            return ServiceResult<AdminGrantResultDto>.Fail(ServiceErrorType.Validation, reasonError);
        var adminId = await auditService.GetRequiredAdminIdAsync();

        var candidate = await dbContext.Candidates.FirstOrDefaultAsync(row => row.UserId == userId, cancellationToken);
        if (candidate is null)
            return ServiceResult<AdminGrantResultDto>.Fail(ServiceErrorType.NotFound, "This account has no candidate profile.");

        var plan = await dbContext.Plans.FirstOrDefaultAsync(
            row => row.Code == planCode && row.Audience == PlanAudience.Candidate, cancellationToken);
        if (plan is null || plan.DurationDays <= 0)
            return ServiceResult<AdminGrantResultDto>.Fail(ServiceErrorType.Validation, "Choose a candidate Premium plan to grant.");

        var trimmed = reason.Trim();
        Payment? payment = null;
        await AdminWriteTransaction.RunAsync(dbContext, async () =>
        {
            var now = clock.GetUtcNow().UtcDateTime;
            EntitlementGrants.ApplyCandidatePremium(candidate, plan, now);
            payment = AddManualPayment(adminId, PaymentPurpose.CandidatePremium, trimmed, now, candidateId: candidate.Id, planId: plan.Id);
            await dbContext.SaveChangesAsync(cancellationToken);

            await auditService.LogAsync(
                AuditActions.BillingGrantPremium,
                AuditTargetTypes.User,
                candidate.UserId,
                $"Granted {plan.Code} until {Format(candidate.PremiumUntil)} (payment #{payment.Id}): {trimmed}");
        }, cancellationToken);

        return ServiceResult<AdminGrantResultDto>.Ok(new AdminGrantResultDto(payment!.Id, candidate.PremiumUntil));
    }

    // ------------------------------------------------------------------ helpers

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
        int? jobId = null)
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
            dbContext.Payments.Count(payment => payment.PlanId == plan.Id && payment.Status == PaymentStatus.Paid)));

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

    private static string LikePattern(string term)
    {
        var escaped = term.Trim()
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);
        return $"%{escaped}%";
    }
}
