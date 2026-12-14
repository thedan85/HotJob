using System.Text.RegularExpressions;
using hotjob.Services.Account.EmailChange;
using hotjob.Tests.EmailChangeTests;
using hotjob.Tests.Support;

namespace hotjob.Tests.EmailVerificationTests;

public sealed class EmailChangeTests
{
    [Fact]
    public async Task ChangeKeepsOldAddressUntilConfirmedAndRejectsReplay()
    {
        await using var fx = await TestFixture.CreateAsync();
        var user = await EmailChangeServiceTests.CreateCandidate(fx);
        EmailChangeServiceTests.SignIn(fx, user.Id);
        var sender = new EmailChangeServiceTests.CaptureSender();
        var service = EmailChangeServiceTests.CreateService(fx, sender);
        var request = await service.BeginAsync("Str0ng!Pass1", "new@example.test", "new@example.test");
        Assert.True(request.Success);
        Assert.Equal("old@example.test", user.Email);
        Assert.Equal("old@example.test", user.UserName);
        Assert.True(user.EmailConfirmed);
        var code = Regex.Match(sender.Messages[0].Body, @"\b\d{6}\b").Value;
        Assert.True((await service.ConfirmAsync(request.Data!, code)).Success);
        Assert.Equal("new@example.test", user.Email);
        Assert.Equal("new@example.test", user.UserName);
        Assert.True(user.EmailConfirmed);
        Assert.False((await service.ConfirmAsync(request.Data!, code)).Success);
    }

    [Fact]
    public async Task NewerRequestInvalidatesOlderAndCannotSubstituteTarget()
    {
        await using var fx = await TestFixture.CreateAsync();
        var user = await EmailChangeServiceTests.CreateCandidate(fx);
        EmailChangeServiceTests.SignIn(fx, user.Id);
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var store = new EmailChangeChallengeStore(clock);
        var sender = new EmailChangeServiceTests.CaptureSender();
        var service = EmailChangeServiceTests.CreateService(fx, sender, store, clock);
        var first = await service.BeginAsync("Str0ng!Pass1", "first@example.test", "first@example.test");
        var firstCode = Regex.Match(sender.Messages[0].Body, @"\b\d{6}\b").Value;
        clock.Advance(TimeSpan.FromSeconds(60));
        var second = await service.BeginAsync("Str0ng!Pass1", "second@example.test", "second@example.test");
        var secondCode = Regex.Match(sender.Messages[1].Body, @"\b\d{6}\b").Value;
        Assert.False((await service.ConfirmAsync(first.Data!, firstCode)).Success);
        Assert.True((await service.ConfirmAsync(second.Data!, secondCode)).Success);
        Assert.Equal("second@example.test", user.Email);
    }

    [Fact]
    public async Task DuplicateTargetIsRejectedAtRequestAndConfirmation()
    {
        await using var fx = await TestFixture.CreateAsync();
        var user = await EmailChangeServiceTests.CreateCandidate(fx);
        EmailChangeServiceTests.SignIn(fx, user.Id);
        var sender = new EmailChangeServiceTests.CaptureSender();
        var service = EmailChangeServiceTests.CreateService(fx, sender);
        var pending = await service.BeginAsync("Str0ng!Pass1", "claimed@example.test", "claimed@example.test");
        Assert.True(pending.Success);
        await fx.SeedUserAsync("claimed@example.test");
        var code = Regex.Match(sender.Messages[0].Body, @"\b\d{6}\b").Value;
        Assert.False((await service.ConfirmAsync(pending.Data!, code)).Success);
        Assert.False((await service.BeginAsync("Str0ng!Pass1", "claimed@example.test", "claimed@example.test")).Success);
        Assert.Equal("old@example.test", user.Email);
    }
}
