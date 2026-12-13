using hotjob.Data;
using hotjob.Models.Billing;
using Microsoft.EntityFrameworkCore;

namespace hotjob.Services.Billing;

/// <summary>
/// DB lease for refund resumes: a Refunding payment may be resumed by many callers, but only
/// the lease holder calls VNPay, so concurrent resumes cannot both reach the gateway.
/// Conditional ExecuteUpdate makes acquisition atomic across contexts/instances; release is
/// owner-checked, and an unreleased lease simply expires (crash safety).
/// </summary>
public static class PaymentRefundLease
{
    public static readonly TimeSpan Duration = TimeSpan.FromMinutes(2);

    /// <summary>Lease expiry for a claim starting at <paramref name="nowUtc"/>, truncated to whole seconds.</summary>
    public static DateTime LeaseExpiry(DateTime nowUtc)
    {
        var expiry = nowUtc.Add(Duration);
        return new DateTime(expiry.Ticks - expiry.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc);
    }

    /// <summary>
    /// Atomically takes the lease when none is held or the previous one expired.
    /// Returns the acquired lease expiry, or null when another resume holds it.
    /// </summary>
    public static async Task<DateTime?> TryAcquireAsync(
        ApplicationDbContext dbContext, int paymentId, DateTime nowUtc, CancellationToken cancellationToken = default)
    {
        var leaseExpiry = LeaseExpiry(nowUtc);
        var expiredBefore = new DateTime(nowUtc.Ticks - nowUtc.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc);
        var updated = await dbContext.Payments
            .Where(row => row.Id == paymentId
                && row.Status == PaymentStatus.Refunding
                && (row.RefundLeaseExpiresAt == null || row.RefundLeaseExpiresAt <= expiredBefore))
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(row => row.RefundLeaseExpiresAt, leaseExpiry),
                cancellationToken);
        return updated == 1 ? leaseExpiry : null;
    }

    /// <summary>Releases only the caller's own lease; failures are safe because the lease expires.</summary>
    public static async Task ReleaseAsync(
        ApplicationDbContext dbContext, int paymentId, DateTime leaseExpiry, CancellationToken cancellationToken = default)
    {
        try
        {
            await dbContext.Payments
                .Where(row => row.Id == paymentId && row.RefundLeaseExpiresAt == leaseExpiry)
                .ExecuteUpdateAsync(
                    setters => setters.SetProperty(row => row.RefundLeaseExpiresAt, (DateTime?)null),
                    cancellationToken);
        }
        catch (Exception)
        {
            // The lease expires on its own; a failed release must not mask the refund outcome.
        }
    }
}
