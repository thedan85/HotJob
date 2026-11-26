using hotjob.Models.Billing;
using hotjob.Models.Job;
using hotjob.Models.Users;

namespace hotjob.Services.Billing;

/// <summary>
/// The extension rules for every purchasable entitlement, shared by VNPay confirmation and admin
/// manual grants so both always stack time the same way. Only mutates the tracked entities; the
/// caller saves.
/// </summary>
public static class EntitlementGrants
{
    /// <summary>
    /// Buying the plan the company already has (still active) extends it from the current expiry;
    /// any other plan starts now. A perpetual plan (0 days) never expires.
    /// </summary>
    public static void ApplyEmployerPlan(CompanyProfile company, Plan plan, DateTime now)
    {
        var samePlanActive = company.PlanId == plan.Id
            && company.PlanExpiresAt is { } expiry
            && expiry > now;
        var startsAt = samePlanActive && company.PlanExpiresAt is { } currentExpiry ? currentExpiry : now;

        company.PlanId = plan.Id;
        if (!samePlanActive)
        {
            company.PlanStartedAt = now;
        }

        company.PlanExpiresAt = plan.DurationDays <= 0 ? null : startsAt.AddDays(plan.DurationDays);
    }

    /// <summary>Extends a still-running feature window, otherwise starts a new one now.</summary>
    public static void ApplyFeatured(JobPosting job, int days, DateTime now)
    {
        var startsAt = job.FeaturedUntil is { } featuredUntil && featuredUntil > now ? featuredUntil : now;
        job.FeaturedUntil = startsAt.AddDays(days);
    }

    /// <summary>Extends active Premium from its expiry, otherwise starts now; the profile boost follows Premium.</summary>
    public static void ApplyCandidatePremium(Models.Users.Candidate candidate, Plan plan, DateTime now)
    {
        var active = candidate.PremiumUntil is { } until && until > now;
        var startsAt = active ? candidate.PremiumUntil!.Value : now;
        if (!active)
        {
            candidate.PremiumStartedAt = now;
        }

        candidate.PremiumPlanId = plan.Id;
        candidate.PremiumUntil = startsAt.AddDays(plan.DurationDays);
        candidate.BoostUntil = candidate.PremiumUntil;
    }
}
