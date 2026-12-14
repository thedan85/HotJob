using hotjob.Models.Billing;

namespace hotjob.Services.Billing;

/// <summary>
/// The extension rules for every purchasable entitlement, shared by VNPay confirmation and admin
/// manual grants so both always stack time the same way. Pure computations over the loaded
/// expiry values: callers apply them with a conditional update keyed on those values, so a
/// concurrent grant loses instead of being overwritten (and unrelated writers are unaffected).
/// </summary>
public static class EntitlementGrants
{
    /// <summary>
    /// Buying the plan the company already has (still active) extends it from the current expiry;
    /// any other plan starts now. A perpetual plan (0 days) never expires.
    /// StartedAt is null when the current period continues (leave the stored value unchanged).
    /// </summary>
    public static (int PlanId, DateTime? StartedAt, DateTime? ExpiresAt) ComputeEmployerPlan(
        int? currentPlanId, DateTime? currentExpiry, Plan plan, int durationDays, DateTime now)
    {
        var samePlanActive = currentPlanId == plan.Id
            && currentExpiry is { } expiry
            && expiry > now;
        var startsAt = samePlanActive ? currentExpiry!.Value : now;
        return (
            plan.Id,
            samePlanActive ? null : now,
            durationDays <= 0 ? null : startsAt.AddDays(durationDays));
    }

    /// <summary>Extends a still-running feature window, otherwise starts a new one now.</summary>
    public static DateTime ComputeFeatured(DateTime? currentUntil, int days, DateTime now)
    {
        var startsAt = currentUntil is { } until && until > now ? until : now;
        return startsAt.AddDays(days);
    }

    /// <summary>
    /// Extends active Premium from its expiry, otherwise starts now.
    /// StartedAt is null when the current period continues (leave the stored value unchanged).
    /// </summary>
    public static (DateTime? StartedAt, DateTime PremiumUntil) ComputeCandidatePremium(
        DateTime? currentUntil, int durationDays, DateTime now)
    {
        var active = currentUntil is { } until && until > now;
        var startsAt = active ? currentUntil!.Value : now;
        return (active ? null : now, startsAt.AddDays(durationDays));
    }

    // ------------------------------------------------------------------ refunds
    // Each revoke takes back exactly the time one purchase added, never moving an expiry before now
    // (time already used is not reclaimed). An expiry of "now" means the entitlement has ended.
    // Callers keep their existing guards (plan match, duration > 0) before calling.

    /// <summary>Removes one period from an expiry; the boost/expiry followers copy the result.</summary>
    public static DateTime? RevokedExpiry(DateTime? expiry, int days, DateTime now) => Shorten(expiry, days, now);

    /// <summary>
    /// Returns the unused share of a purchase: a full refund while at least one
    /// whole period remains, a proportional amount when the entitlement ends
    /// sooner, zero once it has expired. A perpetual or unspecified window has
    /// nothing to prorate against, so the full amount is returned.
    /// </summary>
    public static decimal ProratedRefundAmount(decimal amount, DateTime? expiry, int days, DateTime now)
    {
        if (amount <= 0 || days <= 0 || expiry is not { } until)
        {
            return amount > 0 ? amount : 0m;
        }

        var remainingDays = (until - now).TotalDays;
        if (remainingDays <= 0)
        {
            return 0m;
        }

        var unusedDays = Math.Min(days, remainingDays);
        return decimal.Round(amount * (decimal)unusedDays / days, 0, MidpointRounding.AwayFromZero);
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
