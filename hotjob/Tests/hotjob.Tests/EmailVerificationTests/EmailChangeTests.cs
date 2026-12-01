using hotjob.Services.Account.EmailVerification;
using hotjob.Tests.Support;

namespace hotjob.Tests.EmailVerificationTests;

public sealed class EmailChangeTests
{
    [Fact]
    public async Task ChangeKeepsOldAddressUntilConfirmedAndRejectsReplay()
    {
        await using var fx = await TestFixture.CreateAsync();
        var user = await fx.SeedUserAsync("old@example.test");
        var service = new EmailVerificationService(fx.UserManager, fx.Db);
        var request = await service.BeginEmailChangeAsync(user.Id, "new@example.test");

        Assert.True(request.Success);
        Assert.Equal("old@example.test", user.Email);
        Assert.Equal("old@example.test", user.UserName);
        Assert.True(user.EmailConfirmed);
        Assert.True((await service.ConfirmEmailChangeAsync(user.Id, "new@example.test", request.Data!)).Success);
        var changed = await fx.UserManager.FindByIdAsync(user.Id);
        Assert.Equal("new@example.test", changed!.Email);
        Assert.Equal("new@example.test", changed.UserName);
        Assert.True(changed.EmailConfirmed);
        Assert.False((await service.ConfirmEmailChangeAsync(user.Id, "new@example.test", request.Data!)).Success);
    }

    [Fact]
    public async Task NewerRequestInvalidatesOlderAndCannotSubstituteTarget()
    {
        await using var fx = await TestFixture.CreateAsync();
        var user = await fx.SeedUserAsync("old@example.test");
        var service = new EmailVerificationService(fx.UserManager, fx.Db);
        var first = await service.BeginEmailChangeAsync(user.Id, "first@example.test");
        var second = await service.BeginEmailChangeAsync(user.Id, "second@example.test");
        Assert.False((await service.ConfirmEmailChangeAsync(user.Id, "first@example.test", first.Data!)).Success);
        Assert.False((await service.ConfirmEmailChangeAsync(user.Id, "evil@example.test", second.Data!)).Success);
        Assert.Equal("old@example.test", user.Email);
        Assert.True((await service.ConfirmEmailChangeAsync(user.Id, "second@example.test", second.Data!)).Success);
    }

    [Fact]
    public async Task DuplicateTargetIsRejectedAtRequestAndConfirmation()
    {
        await using var fx = await TestFixture.CreateAsync();
        var user = await fx.SeedUserAsync("old@example.test");
        var service = new EmailVerificationService(fx.UserManager, fx.Db);
        var pending = await service.BeginEmailChangeAsync(user.Id, "claimed@example.test");
        Assert.True(pending.Success);
        await fx.SeedUserAsync("claimed@example.test");
        Assert.False((await service.ConfirmEmailChangeAsync(user.Id, "claimed@example.test", pending.Data!)).Success);
        Assert.False((await service.BeginEmailChangeAsync(user.Id, "claimed@example.test")).Success);
        Assert.Equal("old@example.test", user.Email);
    }
}
