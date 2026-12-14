using hotjob.Data;
using hotjob.Models.Billing;
using hotjob.Models.Job;
using hotjob.Models.Users;
using Microsoft.EntityFrameworkCore;

namespace hotjob.Services.Billing;

/// <summary>
/// Resolves the effective plan: a paid plan while it has not expired, otherwise FREE.
/// Usage counts Draft, PendingApproval, Approved and Published jobs, so closing a job frees a slot (contract D7).
/// </summary>
public sealed class EntitlementService(ApplicationDbContext dbContext, TimeProvider timeProvider)
    : IEntitlementService
{
    public async Task<EmployerEntitlement?> GetForUserAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        var employer = await dbContext.Employers
            .AsNoTracking()
            .Include(member => member.Company)
            .FirstOrDefaultAsync(
                member => member.UserId == userId
                    && member.MembershipStatus == MembershipStatus.Active
                    && member.IsActive
                    && member.Company.Status == CompanyStatus.Approved
                    && member.Company.IsActive,
                cancellationToken);

        return employer is null
            ? null
            : await GetForCompanyAsync(employer.CompanyProfileId, employer.IsOwner, cancellationToken);
    }

    public async Task<EmployerEntitlement?> GetForCompanyAsync(
        int companyProfileId,
        bool isOwner,
        CancellationToken cancellationToken = default)
    {
        var company = await dbContext.CompanyProfiles
            .AsNoTracking()
            .FirstOrDefaultAsync(profile => profile.Id == companyProfileId, cancellationToken);
        if (company is null)
        {
            return null;
        }

        var now = timeProvider.GetUtcNow().UtcDateTime;
        var paidPlanActive = company.PlanId is not null
            && (company.PlanExpiresAt is null || company.PlanExpiresAt > now);

        Plan? plan = null;
        if (paidPlanActive)
        {
            plan = await dbContext.Plans
                .AsNoTracking()
                .FirstOrDefaultAsync(candidate => candidate.Id == company.PlanId, cancellationToken);
        }

        plan ??= await dbContext.Plans
            .AsNoTracking()
            .FirstOrDefaultAsync(candidate => candidate.Code == Plan.FreeCode, cancellationToken);

        // The catalogue is seeded at startup; this keeps quota enforcement working if a
        // scratch database has not been seeded yet.
        plan ??= new Plan { Code = Plan.FreeCode, Name = "Free", JobQuota = 1, DurationDays = 0 };

        // Quota bought is the quota kept for the period it granted: only the still-Paid payment
        // whose PaidAt is the current period's PlanStartedAt supplies the snapshot, so a stacked
        // future renewal (or a later catalogue edit) cannot change this period's quota mid-flight.
        // Legacy rows have no snapshot and fall back to the live quota; a refunded/revoked granting
        // payment likewise falls back (its stacked successors never held this period's quota).
        var jobQuota = plan.JobQuota;
        if (paidPlanActive && plan.Code != Plan.FreeCode
            && company.PlanId is { } paidPlanId
            && company.PlanStartedAt is { } periodStartedAt)
        {
            var snapshot = await dbContext.Payments
                .AsNoTracking()
                .Where(payment => payment.CompanyProfileId == companyProfileId
                    && payment.PlanId == paidPlanId
                    && payment.Purpose == PaymentPurpose.EmployerPlan
                    && payment.Status == PaymentStatus.Paid
                    && payment.JobQuotaSnapshot != null
                    && payment.PaidAt == periodStartedAt)
                .OrderByDescending(payment => payment.Id)
                .Select(payment => payment.JobQuotaSnapshot)
                .FirstOrDefaultAsync(cancellationToken);
            if (snapshot is { } snapshottedQuota)
            {
                jobQuota = snapshottedQuota;
            }
        }

        // Every job that is live or on its way to going live holds a slot, so submitting many
        // postings for approval cannot bypass the plan quota. Rejected/Closed/Expired free it.
        var activeJobs = await dbContext.JobPostings
            .AsNoTracking()
            .CountAsync(
                job => job.CompanyProfileId == companyProfileId
                    && (job.Status == JobStatus.Draft
                        || job.Status == JobStatus.PendingApproval
                        || job.Status == JobStatus.Approved
                        || job.Status == JobStatus.Published),
                cancellationToken);

        return new EmployerEntitlement(
            companyProfileId,
            isOwner,
            plan.Code,
            plan.Name,
            jobQuota,
            activeJobs,
            plan.Code == Plan.FreeCode ? null : company.PlanExpiresAt);
    }

    public async Task<IReadOnlyList<Plan>> GetPurchasableEmployerPlansAsync(
        CancellationToken cancellationToken = default) =>
        await dbContext.Plans
            .AsNoTracking()
            .Where(plan => plan.Audience == PlanAudience.Employer && plan.IsActive && plan.Price > 0)
            .OrderBy(plan => plan.SortOrder)
            .ThenBy(plan => plan.Price)
            .ToListAsync(cancellationToken);
}
