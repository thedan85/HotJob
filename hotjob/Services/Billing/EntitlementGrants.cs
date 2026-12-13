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
    public static void ApplyEmployerPlan(CompanyProfile company, Plan plan, int durationDays, DateTime now)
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

        company.PlanExpiresAt = durationDays <= 0 ? null : startsAt.AddDays(durationDays);
    }

    /// <summary>Extends a still-running feature window, otherwise starts a new one now.</summary>
    public static void ApplyFeatured(JobPosting job, int days, DateTime now)
    {
        var startsAt = job.FeaturedUntil is { } featuredUntil && featuredUntil > now ? featuredUntil : now;
        job.FeaturedUntil = startsAt.AddDays(days);
    }

    /// <summary>Extends active Premium from its expiry, otherwise starts now; the profile boost follows Premium.</summary>
    public static void ApplyCandidatePremium(Models.Users.Candidate candidate, Plan plan, int durationDays, DateTime now)
    {
        var active = candidate.PremiumUntil is { } until && until > now;
        var startsAt = active ? candidate.PremiumUntil!.Value : now;
        if (!active)
        {
            candidate.PremiumStartedAt = now;
        }

        candidate.PremiumPlanId = plan.Id;
        candidate.PremiumUntil = startsAt.AddDays(durationDays);
        candidate.BoostUntil = candidate.PremiumUntil;
    }

    // ------------------------------------------------------------------ refunds
    // Each revoke takes back exactly the time one purchase added, never moving an expiry before now
    // (time already used is not reclaimed). An expiry of "now" means the entitlement has ended.

    /// <summary>
    /// Removes one period of <paramref name="plan"/> from the company's expiry. Nothing happens when the
    /// company has since switched plans: switching already discarded the purchased time.
    /// </summary>
    public static void RevokeEmployerPlan(CompanyProfile company, Plan plan, int durationDays, DateTime now)
    {
        if (company.PlanId != plan.Id || durationDays <= 0)
        {
            return;
        }

        company.PlanExpiresAt = Shorten(company.PlanExpiresAt, durationDays, now);
    }

    /// <summary>Removes <paramref name="days"/> from a running feature window.</summary>
    public static void RevokeFeatured(JobPosting job, int days, DateTime now) =>
        job.FeaturedUntil = Shorten(job.FeaturedUntil, days, now);

    /// <summary>Removes one period of <paramref name="plan"/> from Premium; the profile boost follows Premium.</summary>
    public static void RevokeCandidatePremium(Models.Users.Candidate candidate, Plan plan, int durationDays, DateTime now)
    {
        if (candidate.PremiumUntil is null || durationDays <= 0)
        {
            return;
        }

        candidate.PremiumUntil = Shorten(candidate.PremiumUntil, durationDays, now);
        candidate.BoostUntil = candidate.PremiumUntil;
    }

    private static DateTime? Shorten(DateTime? expiry, int days, DateTime now)
    {
        if (expiry is not { } until || until <= now)
        {
            return expiry;
        }

        var shortened = until.AddDays(-days);
        return shortened > now ? shortened : now;
    }
}
