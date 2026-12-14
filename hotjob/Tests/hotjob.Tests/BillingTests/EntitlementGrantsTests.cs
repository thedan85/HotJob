using hotjob.Services.Billing;

namespace hotjob.Tests.BillingTests;

/// <summary>Admin refunds return only the unused part of a purchased entitlement.</summary>
public sealed class EntitlementGrantsTests
{
    private static readonly DateTime Now = new(2026, 11, 29, 8, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void ProratedRefundAmount_UnusedFullPeriod_ReturnsFullAmount()
    {
        var amount = EntitlementGrants.ProratedRefundAmount(500_000m, Now.AddDays(30), 30, Now);

        Assert.Equal(500_000m, amount);
    }

    [Fact]
    public void ProratedRefundAmount_PartialPeriod_RoundsToWholeVnd()
    {
        var amount = EntitlementGrants.ProratedRefundAmount(500_000m, Now.AddDays(5), 30, Now);

        Assert.Equal(83_333m, amount);
    }

    [Fact]
    public void ProratedRefundAmount_AlreadyExpired_ReturnsZero()
    {
        Assert.Equal(0m, EntitlementGrants.ProratedRefundAmount(500_000m, Now.AddDays(-1), 30, Now));
        Assert.Equal(0m, EntitlementGrants.ProratedRefundAmount(500_000m, Now, 30, Now));
    }

    [Fact]
    public void ProratedRefundAmount_PerpetualOrUnspecifiedWindow_ReturnsFullAmount()
    {
        Assert.Equal(500_000m, EntitlementGrants.ProratedRefundAmount(500_000m, Now.AddDays(10), 0, Now));
        Assert.Equal(500_000m, EntitlementGrants.ProratedRefundAmount(500_000m, null, 30, Now));
        Assert.Equal(0m, EntitlementGrants.ProratedRefundAmount(0m, Now.AddDays(30), 30, Now));
    }
}
