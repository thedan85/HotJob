using System.Text.RegularExpressions;
using hotjob.DTOs.Authentication;
using hotjob.Services.Authentication;
using hotjob.Services.Common;
using hotjob.Services.Account.EmailChange;
using hotjob.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.AspNetCore.Identity;
using hotjob.Services.Account.PasswordRecovery;
using hotjob.Tests.PasswordRecoveryTests;

namespace hotjob.Tests.EmailChangeTests;

public sealed class EmailChangeConfirmationTests
{
    [Fact]
    public async Task ConfirmationChangesEmailAndUsernameRevokesSessionsAndRejectsReplay()
    {
        await using var fx = await TestFixture.CreateAsync();
        var user = await EmailChangeServiceTests.CreateCandidate(fx);
        var oldReset = await fx.UserManager.GeneratePasswordResetTokenAsync(user);
        var login = await fx.AuthService.LoginAsync(new LoginRequest { Email = user.Email!, Password = "Str0ng!Pass1" });
        Assert.True(login.Success);
        EmailChangeServiceTests.SignIn(fx, user.Id);
        var sender = new EmailChangeServiceTests.CaptureSender();
        var service = EmailChangeServiceTests.CreateService(fx, sender);
        var begin = await service.BeginAsync("Str0ng!Pass1", "new@example.test", "new@example.test");
        var code = Code(sender);
        Assert.False((await service.ConfirmAsync(begin.Data!, "xxxxxx")).Success);
        Assert.True((await service.ConfirmAsync(begin.Data!, code)).Success);
        fx.Db.ChangeTracker.Clear();
        var changed = await fx.UserManager.FindByIdAsync(user.Id);
        Assert.Equal("new@example.test", changed!.Email);
        Assert.Equal("new@example.test", changed.UserName);
        Assert.True(changed.EmailConfirmed);
        Assert.False((await fx.UserManager.ResetPasswordAsync(changed, oldReset, "An0ther!Pass")).Succeeded);
        Assert.False((await fx.AuthService.GetSessionAsync(login.Data!.RefreshToken)).Success);
        Assert.False((await service.ConfirmAsync(begin.Data!, code)).Success);
        Assert.Equal("old@example.test", sender.Messages[1].To);
        Assert.Contains("n***@example.test", sender.Messages[1].Body);
        Assert.DoesNotContain(code, sender.Messages[1].Body);
        Assert.True((await fx.AuthService.LoginAsync(new LoginRequest { Email = "new@example.test", Password = "Str0ng!Pass1" })).Success);
        Assert.False((await fx.AuthService.LoginAsync(new LoginRequest { Email = "old@example.test", Password = "Str0ng!Pass1" })).Success);
    }

    [Fact]
    public async Task DifferentOwnerAndConflictingEmailCannotConfirm()
    {
        await using var fx = await TestFixture.CreateAsync();
        var user = await EmailChangeServiceTests.CreateCandidate(fx);
        EmailChangeServiceTests.SignIn(fx, user.Id);
        var sender = new EmailChangeServiceTests.CaptureSender();
        var service = EmailChangeServiceTests.CreateService(fx, sender);
        var begin = await service.BeginAsync("Str0ng!Pass1", "new@example.test", "new@example.test");
        var code = Code(sender);
        var other = await fx.SeedUserAsync("other@example.test");
        EmailChangeServiceTests.SignIn(fx, other.Id);
        Assert.False((await service.ConfirmAsync(begin.Data!, code)).Success);
        EmailChangeServiceTests.SignIn(fx, user.Id);
        await fx.SeedUserAsync("new@example.test");
        Assert.False((await service.ConfirmAsync(begin.Data!, code)).Success);
        fx.Db.ChangeTracker.Clear();
        Assert.Equal("old@example.test", (await fx.UserManager.FindByIdAsync(user.Id))!.Email);
    }

    [Fact]
    public async Task PasswordChangeInvalidatesChallenge()
    {
        await using var fx = await TestFixture.CreateAsync();
        var user = await EmailChangeServiceTests.CreateCandidate(fx);
        EmailChangeServiceTests.SignIn(fx, user.Id);
        var sender = new EmailChangeServiceTests.CaptureSender();
        var service = EmailChangeServiceTests.CreateService(fx, sender);
        var begin = await service.BeginAsync("Str0ng!Pass1", "new@example.test", "new@example.test");
        Assert.True((await fx.UserManager.ChangePasswordAsync(user, "Str0ng!Pass1", "N3w!Password")).Succeeded);
        Assert.False((await service.ConfirmAsync(begin.Data!, Code(sender))).Success);
    }

    [Fact]
    public async Task MalformedCodesCountTowardChallengeAttemptLimit()
    {
        await using var fx = await TestFixture.CreateAsync();
        var user = await EmailChangeServiceTests.CreateCandidate(fx);
        EmailChangeServiceTests.SignIn(fx, user.Id);
        var sender = new EmailChangeServiceTests.CaptureSender();
        var service = EmailChangeServiceTests.CreateService(fx, sender);
        var begin = await service.BeginAsync("Str0ng!Pass1", "new@example.test", "new@example.test");
        for (var i = 0; i < 5; i++) Assert.False((await service.ConfirmAsync(begin.Data!, "bad")).Success);
        Assert.False((await service.ConfirmAsync(begin.Data!, Code(sender))).Success);
    }

    [Fact]
    public async Task RevocationFailureRollsBackEmailUsernameAndRevocations()
    {
        await using var fx = await TestFixture.CreateAsync();
        var user = await EmailChangeServiceTests.CreateCandidate(fx);
        var login = await fx.AuthService.LoginAsync(new LoginRequest { Email = user.Email!, Password = "Str0ng!Pass1" });
        EmailChangeServiceTests.SignIn(fx, user.Id);
        var sender = new EmailChangeServiceTests.CaptureSender();
        var service = new EmailChangeService(fx.AuthStateProvider, fx.UserManager, fx.Db, new CircuitDbGate(),
            new EmailChangeChallengeStore(TimeProvider.System), new EmailChangeEmail(sender),
            new FailAfterRevocation(fx.AuthService), NullLogger<EmailChangeService>.Instance);
        var begin = await service.BeginAsync("Str0ng!Pass1", "new@example.test", "new@example.test");
        Assert.False((await service.ConfirmAsync(begin.Data!, Code(sender))).Success);
        fx.Db.ChangeTracker.Clear();
        var reloaded = await fx.UserManager.FindByIdAsync(user.Id);
        Assert.Equal("old@example.test", reloaded!.Email);
        Assert.Equal("old@example.test", reloaded.UserName);
        Assert.True((await fx.AuthService.GetSessionAsync(login.Data!.RefreshToken)).Success);
        Assert.Single(sender.Messages);
    }

    [Fact]
    public async Task RecoveryUsesNewAddressAndCandidateDataIsPreserved()
    {
        await using var fx = await TestFixture.CreateAsync();
        var user = await EmailChangeServiceTests.CreateCandidate(fx);
        var candidate = await fx.Db.Candidates.SingleAsync(c => c.UserId == user.Id);
        var candidateId = candidate.Id;
        var roles = await fx.UserManager.GetRolesAsync(user);
        EmailChangeServiceTests.SignIn(fx, user.Id);
        var sender = new EmailChangeServiceTests.CaptureSender();
        var service = EmailChangeServiceTests.CreateService(fx, sender);
        var begin = await service.BeginAsync("Str0ng!Pass1", "new@example.test", "new@example.test");
        Assert.True((await service.ConfirmAsync(begin.Data!, Code(sender))).Success);
        fx.Db.ChangeTracker.Clear();
        var stored = await fx.Db.Candidates.SingleAsync(c => c.UserId == user.Id);
        Assert.Equal(candidateId, stored.Id);
        Assert.Equal("Candidate", stored.FullName);
        var changed = await fx.UserManager.FindByIdAsync(user.Id);
        Assert.Equal(roles, await fx.UserManager.GetRolesAsync(changed!));
        var recoverySender = new FakeEmailSender();
        var recovery = new PasswordResetDelivery(fx.UserManager, recoverySender,
            Options.Create(new PasswordResetOptions()), NullLogger<PasswordResetDelivery>.Instance);
        await recovery.DeliverAsync(new PasswordResetJob("new@example.test", "https://example.test"), default);
        Assert.Equal("new@example.test", Assert.Single(recoverySender.Messages).To);
        await recovery.DeliverAsync(new PasswordResetJob("old@example.test", "https://example.test"), default);
        Assert.Single(recoverySender.Messages);
    }

    [Fact]
    public async Task ConcurrentConfirmationOnlyCommitsOnce()
    {
        await using var fx = await TestFixture.CreateAsync();
        var user = await EmailChangeServiceTests.CreateCandidate(fx);
        EmailChangeServiceTests.SignIn(fx, user.Id);
        var sender = new EmailChangeServiceTests.CaptureSender();
        var service = EmailChangeServiceTests.CreateService(fx, sender);
        var begin = await service.BeginAsync("Str0ng!Pass1", "new@example.test", "new@example.test");
        var code = Code(sender);
        var results = await Task.WhenAll(service.ConfirmAsync(begin.Data!, code), service.ConfirmAsync(begin.Data!, code));
        Assert.Single(results, result => result.Success);
        Assert.Equal(2, sender.Messages.Count);
    }

    [Fact]
    public async Task NotificationFailureDoesNotRollbackCommittedChange()
    {
        await using var fx = await TestFixture.CreateAsync();
        var user = await EmailChangeServiceTests.CreateCandidate(fx);
        EmailChangeServiceTests.SignIn(fx, user.Id);
        var sender = new EmailChangeServiceTests.CaptureSender();
        var service = EmailChangeServiceTests.CreateService(fx, sender);
        var begin = await service.BeginAsync("Str0ng!Pass1", "new@example.test", "new@example.test");
        var code = Code(sender);
        sender.Fail = true;
        Assert.True((await service.ConfirmAsync(begin.Data!, code)).Success);
        fx.Db.ChangeTracker.Clear();
        Assert.Equal("new@example.test", (await fx.UserManager.FindByIdAsync(user.Id))!.Email);
    }

    [Fact]
    public async Task GoogleLinkAddedAfterInitiationPreventsConfirmation()
    {
        await using var fx = await TestFixture.CreateAsync();
        var user = await EmailChangeServiceTests.CreateCandidate(fx);
        EmailChangeServiceTests.SignIn(fx, user.Id);
        var sender = new EmailChangeServiceTests.CaptureSender();
        var service = EmailChangeServiceTests.CreateService(fx, sender);
        var begin = await service.BeginAsync("Str0ng!Pass1", "new@example.test", "new@example.test");
        Assert.True((await fx.UserManager.AddLoginAsync(user, new UserLoginInfo("Google", "provider-key", "Google"))).Succeeded);
        Assert.False((await service.ConfirmAsync(begin.Data!, Code(sender))).Success);
    }

    [Fact]
    public async Task ExpiredChallengeCannotConfirm()
    {
        await using var fx = await TestFixture.CreateAsync();
        var user = await EmailChangeServiceTests.CreateCandidate(fx);
        EmailChangeServiceTests.SignIn(fx, user.Id);
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var sender = new EmailChangeServiceTests.CaptureSender();
        var service = EmailChangeServiceTests.CreateService(fx, sender, new EmailChangeChallengeStore(clock), clock);
        var begin = await service.BeginAsync("Str0ng!Pass1", "new@example.test", "new@example.test");
        clock.Advance(TimeSpan.FromMinutes(10));
        Assert.False((await service.ConfirmAsync(begin.Data!, Code(sender))).Success);
    }

    private sealed class FailAfterRevocation(IAuthService inner) : IAuthService
    {
        public Task<ServiceResult<AuthTokens>> LoginAsync(LoginRequest request, CancellationToken ct = default) => inner.LoginAsync(request, ct);
        public Task<ServiceResult<AuthTokens>> LoginWithGoogleAsync(string? key, string? email, string? name, CancellationToken ct = default) => inner.LoginWithGoogleAsync(key, email, name, ct);
        public Task<ServiceResult<AuthTokens>> RefreshAsync(string? token, CancellationToken ct = default) => inner.RefreshAsync(token, ct);
        public Task<ServiceResult<AuthTokens>> GetSessionAsync(string? token, CancellationToken ct = default) => inner.GetSessionAsync(token, ct);
        public async Task<ServiceResult> LogoutAsync(string? token, string? id, CancellationToken ct = default)
        {
            await inner.LogoutAsync(token, id, ct);
            throw new InvalidOperationException("Simulated failure after revocation.");
        }
    }

    private static string Code(EmailChangeServiceTests.CaptureSender sender) =>
        Regex.Match(sender.Messages[0].Body, @"\b\d{6}\b").Value;
}
