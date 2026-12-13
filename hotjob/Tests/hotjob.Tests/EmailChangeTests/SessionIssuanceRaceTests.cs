using System.Text.RegularExpressions;
using hotjob.Data;
using hotjob.DTOs.Authentication;
using hotjob.Models.Users;
using hotjob.Services.Authentication;
using hotjob.Tests.Support;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace hotjob.Tests.EmailChangeTests;

public sealed class SessionIssuanceRaceTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConfirmationRevokesConcurrentIssuance(bool refresh)
    {
        await using var fx = await TestFixture.CreateAsync();
        var user = await EmailChangeServiceTests.CreateCandidate(fx);
        var initial = await fx.AuthService.LoginAsync(new LoginRequest { Email = user.Email!, Password = "Str0ng!Pass1" });
        Assert.True(initial.Success);
        EmailChangeServiceTests.SignIn(fx, user.Id);
        var sender = new EmailChangeServiceTests.CaptureSender();
        var change = EmailChangeServiceTests.CreateService(fx, sender);
        var challenge = await change.BeginAsync("Str0ng!Pass1", "new@example.test", "new@example.test");
        var code = Regex.Match(sender.Messages[0].Body, @"\b\d{6}\b").Value;
        using var scope = fx.Services.CreateScope();
        using var blocker = new BlockingTokenService(fx.TokenService);
        var auth = new AuthService(scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>(),
            scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(), blocker,
            Options.Create(new JwtOptions { RefreshTokenDays = 7 }), TimeProvider.System, NullLogger<AuthService>.Instance);
        var issuing = Task.Run(() => refresh
            ? auth.RefreshAsync(initial.Data!.RefreshToken)
            : auth.LoginAsync(new LoginRequest { Email = user.Email!, Password = "Str0ng!Pass1" }));
        Assert.True(blocker.Entered.Wait(TimeSpan.FromSeconds(10)));
        try
        {
            var confirming = change.ConfirmAsync(challenge.Data!, code);
            await Task.WhenAny(confirming, Task.Delay(500));
            blocker.Release.Set();
            var issued = await issuing;
            Assert.True(issued.Success);
            Assert.True((await confirming).Success);
            fx.Db.ChangeTracker.Clear();
            Assert.False((await fx.AuthService.GetSessionAsync(issued.Data!.RefreshToken)).Success);
        }
        finally { blocker.Release.Set(); }
    }

    private sealed class BlockingTokenService(ITokenService inner) : ITokenService, IDisposable
    {
        public ManualResetEventSlim Entered { get; } = new();
        public ManualResetEventSlim Release { get; } = new();
        public string CreateAccessToken(ApplicationUser user, IList<string> roles, out DateTime expiresAtUtc)
        {
            Entered.Set();
            if (!Release.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException();
            return inner.CreateAccessToken(user, roles, out expiresAtUtc);
        }
        public string GenerateRefreshToken() => inner.GenerateRefreshToken();
        public System.Security.Claims.ClaimsPrincipal? ValidateAccessToken(string? accessToken) => inner.ValidateAccessToken(accessToken);
        public string HashToken(string token) => inner.HashToken(token);
        public void Dispose() { Entered.Dispose(); Release.Dispose(); }
    }
}
