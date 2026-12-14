using hotjob.DTOs.Authentication;
using hotjob.Tests.Support;

namespace hotjob.Tests.EmailVerificationTests;

public sealed class VerificationAuthenticationTests
{
    [Fact]
    public async Task CorrectPasswordRequiresConfirmationButWrongPasswordIsGeneric()
    {
        await using var fx = await TestFixture.CreateAsync();
        var user = await fx.SeedUserAsync("candidate@example.test", "Str0ng!Pass1");
        user.EmailConfirmed = false;
        Assert.True((await fx.UserManager.UpdateAsync(user)).Succeeded);
        var wrong = await fx.AuthService.LoginAsync(new LoginRequest
            { Email = user.Email!, Password = "incorrect" });
        var correct = await fx.AuthService.LoginAsync(new LoginRequest
            { Email = user.Email!, Password = "Str0ng!Pass1" });
        Assert.False(wrong.Success);
        Assert.Contains("Invalid email or password", wrong.Errors.Single());
        Assert.False(correct.Success);
        Assert.Contains("verify", correct.Errors.Single(), StringComparison.OrdinalIgnoreCase);
        Assert.Empty(fx.Db.RefreshTokens);
    }

    [Fact]
    public async Task RefreshAndRestoreRejectUnconfirmedAccounts()
    {
        await using var fx = await TestFixture.CreateAsync();
        var user = await fx.SeedUserAsync("candidate@example.test", "Str0ng!Pass1");
        var login = await fx.AuthService.LoginAsync(new LoginRequest
            { Email = user.Email!, Password = "Str0ng!Pass1" });
        Assert.True(login.Success);
        user.EmailConfirmed = false;
        Assert.True((await fx.UserManager.UpdateAsync(user)).Succeeded);
        Assert.False((await fx.AuthService.GetSessionAsync(login.Data!.RefreshToken)).Success);
        Assert.False((await fx.AuthService.RefreshAsync(login.Data.RefreshToken)).Success);
    }
}
