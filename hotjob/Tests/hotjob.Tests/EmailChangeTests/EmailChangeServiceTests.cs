using System.Security.Claims;
using hotjob.Data;
using hotjob.Models.Users;
using hotjob.Services.Account.EmailChange;
using hotjob.Services.Authentication;
using hotjob.Services.Common;
using hotjob.Services.Email;
using hotjob.Tests.Support;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging.Abstractions;

namespace hotjob.Tests.EmailChangeTests;

public sealed class EmailChangeServiceTests
{
    [Fact]
    public async Task StatusReportsEligibilityAndActualChallengeTimes()
    {
        await using var fx = await TestFixture.CreateAsync();
        var user = await CreateCandidate(fx);
        SignIn(fx, user.Id);
        var now = DateTimeOffset.UtcNow;
        var clock = new FakeTimeProvider(now);
        var sender = new CaptureSender();
        var service = CreateService(fx, sender, clock: clock);
        Assert.True((await service.GetStatusAsync()).Data!.Eligible);
        var begin = await service.BeginAsync("Str0ng!Pass1", "new@example.test", "new@example.test");
        var status = (await service.GetStatusAsync()).Data!;
        Assert.Equal(begin.Data, status.Challenge!.Id);
        Assert.Equal(now.AddMinutes(10), status.Challenge.ExpiresAt);
        Assert.Equal(now.AddSeconds(60), status.Challenge.ResendAfter);
        Assert.Contains(status.Challenge.ExpiresAt.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss.fff 'UTC'",
            System.Globalization.CultureInfo.InvariantCulture), Assert.Single(sender.Messages).Body);
        Assert.True((await fx.UserManager.AddLoginAsync(user, new UserLoginInfo("Google", "key", "Google"))).Succeeded);
        Assert.False((await service.GetStatusAsync()).Data!.Eligible);
    }

    [Fact]
    public async Task RequiresTrustedAuthenticationAndCorrectPassword()
    {
        await using var fx = await TestFixture.CreateAsync();
        var user = await CreateCandidate(fx);
        var sender = new CaptureSender();
        var service = CreateService(fx, sender);
        Assert.False((await service.BeginAsync("Str0ng!Pass1", "new@example.test", "new@example.test")).Success);
        SignIn(fx, user.Id);
        Assert.False((await service.BeginAsync("wrong", "new@example.test", "new@example.test")).Success);
        var result = await service.BeginAsync("Str0ng!Pass1", "new@example.test", "new@example.test");
        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal("old@example.test", user.Email);
        Assert.Single(sender.Messages);
    }

    [Fact]
    public async Task RejectsInvalidUnchangedDuplicateAndLinkedAccounts()
    {
        await using var fx = await TestFixture.CreateAsync();
        var user = await CreateCandidate(fx);
        await fx.SeedUserAsync("taken@example.test");
        SignIn(fx, user.Id);
        var service = CreateService(fx, new CaptureSender());
        Assert.False((await service.BeginAsync("Str0ng!Pass1", "bad", "bad")).Success);
        Assert.False((await service.BeginAsync("Str0ng!Pass1", "old@example.test", "old@example.test")).Success);
        Assert.False((await service.BeginAsync("Str0ng!Pass1", "new@example.test", "different@example.test")).Success);
        Assert.False((await service.BeginAsync("Str0ng!Pass1", "taken@example.test", "taken@example.test")).Success);
        Assert.True((await fx.UserManager.AddLoginAsync(user, new UserLoginInfo("Google", "key", "Google"))).Succeeded);
        Assert.False((await service.BeginAsync("Str0ng!Pass1", "new@example.test", "new@example.test")).Success);
    }

    [Fact]
    public async Task DisabledOrUnverifiedAccountCannotBegin()
    {
        await using var fx = await TestFixture.CreateAsync();
        var user = await CreateCandidate(fx);
        SignIn(fx, user.Id);
        var service = CreateService(fx, new CaptureSender());
        user.IsActive = false;
        Assert.True((await fx.UserManager.UpdateAsync(user)).Succeeded);
        Assert.False((await service.BeginAsync("Str0ng!Pass1", "new@example.test", "new@example.test")).Success);
        user.IsActive = true;
        user.EmailConfirmed = false;
        Assert.True((await fx.UserManager.UpdateAsync(user)).Succeeded);
        Assert.False((await service.BeginAsync("Str0ng!Pass1", "new@example.test", "new@example.test")).Success);
    }

    [Fact]
    public async Task PasswordlessOrNonCandidateAccountCannotBegin()
    {
        await using var fx = await TestFixture.CreateAsync();
        var user = await fx.SeedUserAsync("employer@example.test", role: AppRoles.Employer);
        SignIn(fx, user.Id);
        var service = CreateService(fx, new CaptureSender());
        Assert.False((await service.BeginAsync("Str0ng!Pass1", "new@example.test", "new@example.test")).Success);
        var candidate = await CreateCandidate(fx);
        Assert.True((await fx.UserManager.RemovePasswordAsync(candidate)).Succeeded);
        SignIn(fx, candidate.Id);
        Assert.False((await service.BeginAsync("Str0ng!Pass1", "new@example.test", "new@example.test")).Success);
    }

    [Fact]
    public async Task CancelMakesTheCodeUnusable()
    {
        await using var fx = await TestFixture.CreateAsync();
        var user = await CreateCandidate(fx);
        SignIn(fx, user.Id);
        var sender = new CaptureSender();
        var service = CreateService(fx, sender);
        var begin = await service.BeginAsync("Str0ng!Pass1", "new@example.test", "new@example.test");
        Assert.True((await service.CancelAsync()).Success);
        var code = System.Text.RegularExpressions.Regex.Match(sender.Messages[0].Body, @"\b\d{6}\b").Value;
        Assert.False((await service.ConfirmAsync(begin.Data!, code)).Success);
    }

    [Fact]
    public async Task FailedDeliveryDoesNotActivateChallenge()
    {
        await using var fx = await TestFixture.CreateAsync();
        var user = await CreateCandidate(fx);
        SignIn(fx, user.Id);
        var sender = new CaptureSender { Fail = true };
        var service = CreateService(fx, sender);
        Assert.False((await service.BeginAsync("Str0ng!Pass1", "new@example.test", "new@example.test")).Success);
        Assert.Equal("old@example.test", user.Email);
    }

    internal static async Task<ApplicationUser> CreateCandidate(TestFixture fx)
    {
        var user = await fx.SeedUserAsync("old@example.test");
        fx.Db.Candidates.Add(new Candidate { UserId = user.Id, FullName = "Candidate" });
        await fx.Db.SaveChangesAsync();
        return user;
    }

    internal static void SignIn(TestFixture fx, string id) =>
        fx.AuthStateProvider.SignIn(new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, id)], "Test")));

    internal static EmailChangeService CreateService(TestFixture fx, CaptureSender sender,
        EmailChangeChallengeStore? store = null, TimeProvider? clock = null) =>
        new(fx.AuthStateProvider, fx.UserManager, fx.Db, new CircuitDbGate(),
            store ?? new EmailChangeChallengeStore(clock ?? TimeProvider.System),
            new EmailChangeEmail(sender), fx.AuthService, NullLogger<EmailChangeService>.Instance);

    internal sealed class CaptureSender : IEmailSender
    {
        public List<(string To, string Body)> Messages { get; } = [];
        public bool Fail { get; set; }
        public Task SendAsync(string to, string subject, string htmlBody, CancellationToken ct = default)
        {
            if (Fail) throw new InvalidOperationException("Simulated delivery failure.");
            Messages.Add((to, htmlBody));
            return Task.CompletedTask;
        }
    }
}
