using System.Security.Claims;
using hotjob.Data;
using hotjob.Models.Users;
using hotjob.Services.Authentication;
using hotjob.Services.Common;
using hotjob.Tests.Support;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace hotjob.Tests;

/// <summary>
/// Locking accounts: admins cannot lock themselves or other admins, a lock revokes sessions,
/// and disabled users lose access through both the JWT API and open Blazor circuits.
/// </summary>
public sealed class AccountLockSafetyTests
{
    [Fact]
    public async Task Admin_CannotDisableOwnAccount()
    {
        await using var fx = await TestFixture.CreateAsync();
        var admin = await fx.SeedUserAsync("admin@example.com", role: AppRoles.Admin);
        fx.SignInAdmin(admin.Id, admin.Email!);

        var result = await fx.CreateAdminService().SetUserActiveAsync(admin.Id, active: false);

        Assert.False(result.Success);
        Assert.Equal(ServiceErrorType.Conflict, result.ErrorType);
        Assert.True((await fx.Db.Users.AsNoTracking().SingleAsync(u => u.Id == admin.Id)).IsActive);
        Assert.Empty(await fx.Db.AdminAuditLogs.ToListAsync());
    }

    [Fact]
    public async Task Admin_CannotDisableAnotherAdmin()
    {
        await using var fx = await TestFixture.CreateAsync();
        var admin = await fx.SeedUserAsync("admin@example.com", role: AppRoles.Admin);
        var other = await fx.SeedUserAsync("other-admin@example.com", role: AppRoles.Admin);
        fx.SignInAdmin(admin.Id, admin.Email!);

        var result = await fx.CreateAdminService().SetUserActiveAsync(other.Id, active: false);

        Assert.False(result.Success);
        Assert.Equal(ServiceErrorType.Conflict, result.ErrorType);
        Assert.True((await fx.Db.Users.AsNoTracking().SingleAsync(u => u.Id == other.Id)).IsActive);
        Assert.Empty(await fx.Db.AdminAuditLogs.ToListAsync());
    }

    [Fact]
    public async Task Admin_CanReEnableDisabledAdmin()
    {
        await using var fx = await TestFixture.CreateAsync();
        var admin = await fx.SeedUserAsync("admin@example.com", role: AppRoles.Admin);
        var other = await fx.SeedUserAsync("other-admin@example.com", role: AppRoles.Admin);
        other.IsActive = false;
        await fx.Db.SaveChangesAsync();
        fx.SignInAdmin(admin.Id, admin.Email!);

        var result = await fx.CreateAdminService().SetUserActiveAsync(other.Id, active: true);

        Assert.True(result.Success);
        Assert.True((await fx.Db.Users.AsNoTracking().SingleAsync(u => u.Id == other.Id)).IsActive);
    }

    [Fact]
    public async Task DisablingUser_RevokesActiveRefreshTokens_AndLeavesOldRevocationsAlone()
    {
        await using var fx = await TestFixture.CreateAsync();
        var admin = await fx.SeedUserAsync("admin@example.com", role: AppRoles.Admin);
        var target = await fx.SeedUserAsync("target@example.com");
        var bystander = await fx.SeedUserAsync("bystander@example.com");
        var now = DateTime.UtcNow;
        var oldRevokedAt = now.AddDays(-1);
        fx.Db.RefreshTokens.AddRange(
            new RefreshToken { TokenHash = "t-active-1", UserId = target.Id, CreatedAtUtc = now, ExpiresAtUtc = now.AddDays(7) },
            new RefreshToken { TokenHash = "t-active-2", UserId = target.Id, CreatedAtUtc = now, ExpiresAtUtc = now.AddDays(7) },
            new RefreshToken
            {
                TokenHash = "t-rotated", UserId = target.Id, CreatedAtUtc = now, ExpiresAtUtc = now.AddDays(7),
                RevokedAtUtc = oldRevokedAt, RevokedReason = "Rotated"
            },
            new RefreshToken { TokenHash = "b-active", UserId = bystander.Id, CreatedAtUtc = now, ExpiresAtUtc = now.AddDays(7) });
        await fx.Db.SaveChangesAsync();
        fx.SignInAdmin(admin.Id, admin.Email!);

        var result = await fx.CreateAdminService().SetUserActiveAsync(target.Id, active: false);

        Assert.True(result.Success);
        var tokens = await fx.Db.RefreshTokens.AsNoTracking().ToDictionaryAsync(t => t.TokenHash);
        Assert.Equal("AccountDisabled", tokens["t-active-1"].RevokedReason);
        Assert.Equal("AccountDisabled", tokens["t-active-2"].RevokedReason);
        Assert.NotNull(tokens["t-active-1"].RevokedAtUtc);
        Assert.Equal("Rotated", tokens["t-rotated"].RevokedReason);
        Assert.Null(tokens["b-active"].RevokedAtUtc);
    }

    [Fact]
    public async Task DisabledUser_CannotRefreshOrRestoreSession()
    {
        await using var fx = await TestFixture.CreateAsync();
        var admin = await fx.SeedUserAsync("admin@example.com", role: AppRoles.Admin);
        var target = await fx.SeedUserAsync("target@example.com");
        var login = await fx.AuthService.LoginAsync(
            new hotjob.DTOs.Authentication.LoginRequest { Email = "target@example.com", Password = "Str0ng!Pass1" });
        Assert.True(login.Success);
        fx.SignInAdmin(admin.Id, admin.Email!);
        Assert.True((await fx.CreateAdminService().SetUserActiveAsync(target.Id, active: false)).Success);

        // Re-enable: the old refresh token must stay dead.
        Assert.True((await fx.CreateAdminService().SetUserActiveAsync(target.Id, active: true)).Success);
        fx.Db.ChangeTracker.Clear();

        Assert.False((await fx.AuthService.GetSessionAsync(login.Data!.RefreshToken)).Success);
        Assert.False((await fx.AuthService.RefreshAsync(login.Data!.RefreshToken)).Success);
    }

    [Fact]
    public async Task JwtValidation_AcceptsActiveUser()
    {
        await using var fx = await TestFixture.CreateAsync();
        var user = await fx.SeedUserAsync("user@example.com");

        var context = TokenContext(fx, user.Id, user.SecurityStamp);
        await ActiveAccountTokenValidation.RejectInactiveAccountAsync(context);

        Assert.Null(context.Result);
    }

    [Fact]
    public async Task JwtValidation_RejectsDisabledUser()
    {
        await using var fx = await TestFixture.CreateAsync();
        var user = await fx.SeedUserAsync("user@example.com");
        user.IsActive = false;
        await fx.Db.SaveChangesAsync();

        var context = TokenContext(fx, user.Id, user.SecurityStamp);
        await ActiveAccountTokenValidation.RejectInactiveAccountAsync(context);

        Assert.NotNull(context.Result?.Failure);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task JwtValidation_RejectsTokenWithoutOrWithAnOutdatedStamp(bool outdated)
    {
        await using var fx = await TestFixture.CreateAsync();
        var user = await fx.SeedUserAsync("user@example.com");

        var context = TokenContext(fx, user.Id, outdated ? "stamp-before-a-password-reset" : null);
        await ActiveAccountTokenValidation.RejectInactiveAccountAsync(context);

        Assert.NotNull(context.Result?.Failure);
    }

    [Theory]
    [InlineData("missing-user")]
    [InlineData(null)]
    public async Task JwtValidation_RejectsUnknownOrMissingSubject(string? userId)
    {
        await using var fx = await TestFixture.CreateAsync();

        var context = TokenContext(fx, userId);
        await ActiveAccountTokenValidation.RejectInactiveAccountAsync(context);

        Assert.NotNull(context.Result?.Failure);
    }

    [Fact]
    public async Task Circuit_SignsOutDisabledUser()
    {
        await using var fx = await TestFixture.CreateAsync();
        var user = await fx.SeedUserAsync("user@example.com");
        var (handler, session, provider) = CreateCircuit(fx);
        Assert.True(provider.SignIn(Tokens(fx, user)));
        user.IsActive = false;
        await fx.Db.SaveChangesAsync();

        Assert.False(await handler.RevalidateAsync(CancellationToken.None));

        Assert.False(session.IsAuthenticated);
        var state = await provider.GetAuthenticationStateAsync();
        Assert.False(state.User.Identity?.IsAuthenticated ?? false);
    }

    [Fact]
    public async Task Circuit_KeepsActiveAndAnonymousSessions()
    {
        await using var fx = await TestFixture.CreateAsync();
        var user = await fx.SeedUserAsync("user@example.com");
        var (handler, session, provider) = CreateCircuit(fx);

        Assert.True(await handler.RevalidateAsync(CancellationToken.None));

        Assert.True(provider.SignIn(Tokens(fx, user)));
        Assert.True(await handler.RevalidateAsync(CancellationToken.None));
        Assert.True(session.IsAuthenticated);
    }

    [Fact]
    public async Task Circuit_KeepsEmployerWhoseMembershipWasRejectedSignedInAsCandidate()
    {
        await using var fx = await TestFixture.CreateAsync();
        var user = await fx.SeedUserAsync("boss@example.com", role: AppRoles.Employer);
        var company = new CompanyProfile { CompanyName = "Boss Co", Status = CompanyStatus.Approved };
        fx.Db.CompanyProfiles.Add(company);
        await fx.Db.SaveChangesAsync();
        var employer = new Employer
        {
            UserId = user.Id,
            CompanyProfileId = company.Id,
            FullName = "Boss",
            MembershipStatus = MembershipStatus.Active
        };
        fx.Db.Employers.Add(employer);
        await fx.Db.SaveChangesAsync();

        var (handler, session, provider) = CreateCircuit(fx);
        Assert.True(provider.SignIn(Tokens(fx, user)));
        Assert.True(await handler.RevalidateAsync(CancellationToken.None));
        Assert.True(session.IsAuthenticated);

        employer.MembershipStatus = MembershipStatus.Rejected;
        await fx.Db.SaveChangesAsync();

        // Rejected employers stay signed in as candidates so they can reach
        // BecomeEmployer and reapply; employer pages stay guard-gated.
        Assert.True(await handler.RevalidateAsync(CancellationToken.None));
        Assert.True(session.IsAuthenticated);
    }

    [Fact]
    public async Task Circuit_SignsOutAfterAccessTokenExpiry()
    {
        await using var fx = await TestFixture.CreateAsync();
        var user = await fx.SeedUserAsync("user@example.com");
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var session = new AuthSession();
        var provider = new HotJobAuthStateProvider(session, fx.TokenService);
        var handler = new AccountStatusCircuitHandler(
            session,
            provider,
            fx.Services.GetRequiredService<IServiceScopeFactory>(),
            clock,
            NullLogger<AccountStatusCircuitHandler>.Instance);
        Assert.True(provider.SignIn(Tokens(fx, user)));
        Assert.True(session.IsAuthenticated);

        clock.Advance(TimeSpan.FromMinutes(61));

        Assert.False(await handler.RevalidateAsync(CancellationToken.None));
        Assert.False(session.IsAuthenticated);
    }

    [Fact]
    public async Task Circuit_KeepsPendingEmployerMember()
    {
        await using var fx = await TestFixture.CreateAsync();
        var user = await SeedEmployerUserAsync(fx, "pending-boss@example.com", MembershipStatus.Pending);
        var (handler, session, provider) = CreateCircuit(fx);
        Assert.True(provider.SignIn(Tokens(fx, user)));

        Assert.True(await handler.RevalidateAsync(CancellationToken.None));
        Assert.True(session.IsAuthenticated);
    }

    [Fact]
    public async Task Circuit_KeepsReplacedSessionAfterOldTokenExpiryTime()
    {
        await using var fx = await TestFixture.CreateAsync();
        var user = await fx.SeedUserAsync("user@example.com");
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var session = new AuthSession();
        var provider = new HotJobAuthStateProvider(session, fx.TokenService);
        var handler = new AccountStatusCircuitHandler(
            session,
            provider,
            fx.Services.GetRequiredService<IServiceScopeFactory>(),
            clock,
            NullLogger<AccountStatusCircuitHandler>.Instance);
        Assert.True(provider.SignIn(Tokens(fx, user)));

        // Replace the session with a fresh one expiring far in the future, then
        // let the handler clock pass the OLD token's expiry: the new session
        // (captured at tick start) must survive.
        session.SetTokens(new AuthTokens(
            "fresh-access",
            clock.UtcNow.UtcDateTime.AddHours(2),
            string.Empty,
            clock.UtcNow.UtcDateTime.AddDays(1),
            user.Id,
            user.Email!,
            [AppRoles.Candidate])
        {
            StampFingerprint = SessionStamp.Fingerprint(user.SecurityStamp)
        });
        clock.Advance(TimeSpan.FromMinutes(61));

        Assert.True(await handler.RevalidateAsync(CancellationToken.None));
        Assert.True(session.IsAuthenticated);
    }

    [Fact]
    public async Task Circuit_KeepsSuspendedEmployerSignedInAsCandidate()
    {
        await using var fx = await TestFixture.CreateAsync();
        var user = await SeedEmployerUserAsync(fx, "suspended-boss@example.com", MembershipStatus.Active, employerActive: false);
        var (handler, session, provider) = CreateCircuit(fx);
        Assert.True(provider.SignIn(Tokens(fx, user)));

        Assert.True(await handler.RevalidateAsync(CancellationToken.None));
        Assert.True(session.IsAuthenticated);
    }

    [Fact]
    public async Task Circuit_KeepsUserWhenCompanyDeactivatedSignedInAsCandidate()
    {
        await using var fx = await TestFixture.CreateAsync();
        var user = await SeedEmployerUserAsync(fx, "inactive-co-boss@example.com", MembershipStatus.Active, companyActive: false);
        var (handler, session, provider) = CreateCircuit(fx);
        Assert.True(provider.SignIn(Tokens(fx, user)));

        // A deactivated company keeps candidate access too (employer pages stay guarded).
        Assert.True(await handler.RevalidateAsync(CancellationToken.None));
        Assert.True(session.IsAuthenticated);
    }

    private static async Task<ApplicationUser> SeedEmployerUserAsync(
        TestFixture fx, string email, MembershipStatus membership, bool employerActive = true, bool companyActive = true)
    {
        var user = await fx.SeedUserAsync(email, "Str0ng!Pass1", AppRoles.Employer);
        var company = new CompanyProfile
        {
            CompanyName = $"Co {Guid.NewGuid():N}",
            Status = CompanyStatus.Approved,
            IsActive = companyActive
        };
        fx.Db.CompanyProfiles.Add(company);
        await fx.Db.SaveChangesAsync();
        fx.Db.Employers.Add(new Employer
        {
            UserId = user.Id,
            CompanyProfileId = company.Id,
            FullName = "Boss",
            MembershipStatus = membership,
            IsActive = employerActive
        });
        await fx.Db.SaveChangesAsync();
        fx.Db.ChangeTracker.Clear();
        return user;
    }

    [Fact]
    public async Task Circuit_DoesNotClearSessionReplacedDuringRevalidation()
    {
        await using var fx = await TestFixture.CreateAsync();
        var user = await fx.SeedUserAsync("user@example.com");
        var session = new AuthSession();
        var provider = new HotJobAuthStateProvider(session, fx.TokenService);
        Assert.True(provider.SignIn(Tokens(fx, user)));

        // Rotate the stamp so the captured session fails revalidation.
        Assert.True((await fx.UserManager.UpdateSecurityStampAsync(user)).Succeeded);

        var replaced = false;
        var factory = new ReplacingScopeFactory(
            fx.Services.GetRequiredService<IServiceScopeFactory>(),
            () =>
            {
                if (replaced) return;
                replaced = true;
                // Interleave: a fresh sign-in (same user, new stamp) lands while
                // this revalidation is between capture and its sign-out decision.
                Assert.True(provider.SignIn(Tokens(fx, user)));
            });
        var handler = new AccountStatusCircuitHandler(
            session,
            provider,
            factory,
            TimeProvider.System,
            NullLogger<AccountStatusCircuitHandler>.Instance);

        var result = await handler.RevalidateAsync(CancellationToken.None);

        Assert.True(replaced);
        Assert.False(result);
        // Old code signed out unconditionally here (same user), clearing the
        // replacement session; the snapshot guard must preserve it.
        Assert.True(session.IsAuthenticated);
    }

    private sealed class ReplacingScopeFactory(IServiceScopeFactory inner, Action onDbContext) : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => new ReplacingScope(inner.CreateScope(), onDbContext);

        private sealed class ReplacingScope(IServiceScope innerScope, Action callback) : IServiceScope
        {
            public IServiceProvider ServiceProvider => new ReplacingProvider(innerScope.ServiceProvider, callback);
            public void Dispose() => innerScope.Dispose();
        }

        private sealed class ReplacingProvider(IServiceProvider innerProvider, Action callback) : IServiceProvider
        {
            public object? GetService(Type serviceType)
            {
                if (serviceType == typeof(ApplicationDbContext))
                    callback();
                return innerProvider.GetService(serviceType);
            }
        }
    }

    private static TokenValidatedContext TokenContext(TestFixture fx, string? userId, string? securityStamp = null)
    {
        var claims = new List<Claim>();
        if (userId is not null)
            claims.Add(new Claim(ClaimTypes.NameIdentifier, userId));
        if (securityStamp is not null)
            claims.Add(new Claim(SessionStamp.ClaimType, SessionStamp.Fingerprint(securityStamp)));
        var httpContext = new DefaultHttpContext { RequestServices = fx.Services.CreateScope().ServiceProvider };
        var scheme = new AuthenticationScheme(JwtBearerDefaults.AuthenticationScheme, null, typeof(JwtBearerHandler));
        return new TokenValidatedContext(httpContext, scheme, new JwtBearerOptions())
        {
            Principal = new ClaimsPrincipal(new ClaimsIdentity(claims, "TestJwt"))
        };
    }

    private static (AccountStatusCircuitHandler Handler, AuthSession Session, HotJobAuthStateProvider Provider)
        CreateCircuit(TestFixture fx)
    {
        var session = new AuthSession();
        var provider = new HotJobAuthStateProvider(session, fx.TokenService);
        var handler = new AccountStatusCircuitHandler(
            session,
            provider,
            fx.Services.GetRequiredService<IServiceScopeFactory>(),
            TimeProvider.System,
            NullLogger<AccountStatusCircuitHandler>.Instance);
        return (handler, session, provider);
    }

    /// <summary>What the browser relays after login: a real access token for the user.</summary>
    private static AuthTokens Tokens(TestFixture fx, ApplicationUser user)
    {
        var accessToken = fx.TokenService.CreateAccessToken(user, [AppRoles.Candidate], out var expiresAtUtc);
        return new AuthTokens(accessToken, expiresAtUtc, string.Empty, DateTime.UtcNow, user.Id, user.Email!, [AppRoles.Candidate]);
    }
}
