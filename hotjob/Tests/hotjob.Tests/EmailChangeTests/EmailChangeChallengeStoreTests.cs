using hotjob.Services.Account.EmailChange;
using hotjob.Tests.Support;

namespace hotjob.Tests.EmailChangeTests;

public sealed class EmailChangeChallengeStoreTests
{
    [Fact]
    public void ResendInvalidatesPreviousCodeAndExpiryIsEnforced()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var store = new EmailChangeChallengeStore(clock);
        var first = store.Issue("user", "old@test.example", "new@test.example", "NEW@TEST.EXAMPLE", "stamp")!;
        Assert.True(store.Activate("user", first.Id));
        Assert.Null(store.Issue("user", "old@test.example", "new@test.example", "NEW@TEST.EXAMPLE", "stamp"));
        clock.Advance(TimeSpan.FromSeconds(60));
        var second = store.Issue("user", "old@test.example", "new@test.example", "NEW@TEST.EXAMPLE", "stamp")!;
        Assert.True(store.Activate("user", second.Id));
        Assert.Null(store.Claim("user", first.Id, first.Code));
        clock.Advance(TimeSpan.FromMinutes(10));
        Assert.Null(store.Claim("user", second.Id, second.Code));
    }

    [Fact]
    public void FiveIncorrectCodesCancelChallengeAndOwnershipIsEnforced()
    {
        var store = new EmailChangeChallengeStore(new FakeTimeProvider(DateTimeOffset.UtcNow));
        var issued = store.Issue("user", "old", "new", "NEW", "stamp")!;
        Assert.True(store.Activate("user", issued.Id));
        Assert.Null(store.Claim("other", issued.Id, issued.Code));
        for (var i = 0; i < 5; i++)
            Assert.Null(store.Claim("user", issued.Id, issued.Code == "000000" ? "000001" : "000000"));
        Assert.Null(store.Claim("user", issued.Id, issued.Code));
    }

    [Fact]
    public void ConcurrentClaimsHaveOnlyOneWinnerAndCancelPreventsReplay()
    {
        var store = new EmailChangeChallengeStore(new FakeTimeProvider(DateTimeOffset.UtcNow));
        var issued = store.Issue("user", "old", "new", "NEW", "stamp")!;
        Assert.True(store.Activate("user", issued.Id));
        var results = Enumerable.Range(0, 20).AsParallel()
            .Select(_ => store.Claim("user", issued.Id, issued.Code)).ToArray();
        Assert.Single(results.Where(result => result is not null));
        store.Consume("user", issued.Id);
        Assert.Null(store.Claim("user", issued.Id, issued.Code));
        store.Cancel("user");
    }

    [Fact]
    public void AccountLimitsSurviveCancellationAndStoreFailsClosedAtCapacity()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var store = new EmailChangeChallengeStore(clock, 1);
        for (var i = 0; i < 5; i++) Assert.True(store.ChargePassword("one"));
        Assert.False(store.ChargePassword("one"));
        Assert.False(store.ChargePassword("two"));
        store.Cancel("one");
        Assert.False(store.ChargePassword("one"));
        clock.Advance(TimeSpan.FromMinutes(15));
        Assert.True(store.ChargePassword("two"));
    }

    [Fact]
    public void DeliveryAndVerificationLimitsPersistAcrossChallenges()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var store = new EmailChangeChallengeStore(clock);
        for (var i = 0; i < 5; i++) Assert.True(store.ChargeDelivery("user"));
        Assert.False(store.ChargeDelivery("user"));
        for (var i = 0; i < 10; i++) Assert.True(store.ChargeVerification("user"));
        Assert.False(store.ChargeVerification("user"));
        store.Cancel("user");
        Assert.False(store.ChargeVerification("user"));
        clock.Advance(TimeSpan.FromHours(1));
        Assert.True(store.ChargeDelivery("user"));
        Assert.True(store.ChargeVerification("user"));
    }

    [Fact]
    public void CancellationReportsConflictWhileConfirmationIsInFlight()
    {
        var store = new EmailChangeChallengeStore(new FakeTimeProvider(DateTimeOffset.UtcNow));
        var issued = store.Issue("user", "old", "new", "NEW", "stamp")!;
        Assert.True(store.Activate("user", issued.Id));
        Assert.NotNull(store.Claim("user", issued.Id, issued.Code));
        Assert.False(store.Cancel("user"));
        Assert.True(store.ClaimIsValid("user", issued.Id));
    }
}
