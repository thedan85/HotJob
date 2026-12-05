using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using hotjob.Components;
using hotjob.Data;
using hotjob.DTOs.Authentication;
using hotjob.Models.Users;
using hotjob.Services.Authentication;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace hotjob.Tests;

/// <summary>
/// The circuit's sign-in data is relayed by the browser over JS interop, so it can be forged.
/// Only a valid access token this server issued may sign a circuit in, and the identity, email and
/// roles come from that token.
/// </summary>
public sealed class HotJobAuthStateProviderTests
{
    private const string Secret = "test-secret-key-at-least-32-chars-long";
    private const string Issuer = "HotJobTest";
    private const string Audience = "HotJobTestClient";

    private static TokenService Tokens(string secret = Secret) => new(Options.Create(new JwtOptions
    {
        SecretKey = secret,
        Issuer = Issuer,
        Audience = Audience,
        AccessTokenMinutes = 60
    }));

    private static ApplicationUser User(string id = "user-1", string email = "user@example.com") =>
        new() { Id = id, Email = email, UserName = email, SecurityStamp = "stamp-1" };

    /// <summary>What the browser relays after calling the auth API, optionally tampered with.</summary>
    private static AuthTokens Relayed(string accessToken, string userId, string email, params string[] roles) =>
        new AuthApiResult
        {
            Ok = true,
            Status = 200,
            Data = new AuthResponse(accessToken, DateTime.UtcNow.AddMinutes(60), userId, email, roles, "Display Name")
        }.ToTokens();

    private static string IssueFor(ApplicationUser user, params string[] roles) =>
        Tokens().CreateAccessToken(user, roles, out _);

    [Fact]
    public async Task SignIn_ValidToken_UsesTheTokensIdentity()
    {
        var user = User();
        var provider = new HotJobAuthStateProvider(new AuthSession(), Tokens());

        Assert.True(provider.SignIn(Relayed(IssueFor(user, AppRoles.Candidate), user.Id, user.Email!, AppRoles.Candidate)));

        var state = await provider.GetAuthenticationStateAsync();
        Assert.Equal(user.Id, state.User.FindFirstValue(ClaimTypes.NameIdentifier));
        Assert.Equal(user.Email, state.User.FindFirstValue(ClaimTypes.Email));
        Assert.True(state.User.IsInRole(AppRoles.Candidate));
        Assert.Equal("Display Name", state.User.Identity?.Name);
    }

    [Fact]
    public async Task SignIn_ForgedResultWithoutAValidToken_IsRefused()
    {
        var session = new AuthSession();
        var provider = new HotJobAuthStateProvider(session, Tokens());

        Assert.False(provider.SignIn(Relayed("not-a-jwt", "user-1", "user@example.com", AppRoles.Admin)));

        Assert.False(session.IsAuthenticated);
        var state = await provider.GetAuthenticationStateAsync();
        Assert.False(state.User.Identity?.IsAuthenticated ?? false);
    }

    [Fact]
    public async Task SignIn_IgnoresRolesAndIdentityTheBrowserAddedToARealToken()
    {
        var candidate = User("candidate-1", "candidate@example.com");
        var provider = new HotJobAuthStateProvider(new AuthSession(), Tokens());

        // A genuine candidate token, relayed with the fields rewritten to claim an admin.
        Assert.True(provider.SignIn(Relayed(IssueFor(candidate, AppRoles.Candidate), "admin-1", "admin@example.com", AppRoles.Admin)));

        var state = await provider.GetAuthenticationStateAsync();
        Assert.Equal("candidate-1", state.User.FindFirstValue(ClaimTypes.NameIdentifier));
        Assert.Equal("candidate@example.com", state.User.FindFirstValue(ClaimTypes.Email));
        Assert.False(state.User.IsInRole(AppRoles.Admin));
        Assert.True(state.User.IsInRole(AppRoles.Candidate));
    }

    [Fact]
    public void SignIn_TokenSignedWithAnotherKey_IsRefused()
    {
        var user = User();
        var foreign = Tokens("another-secret-key-that-is-32-chars!").CreateAccessToken(user, [AppRoles.Admin], out _);
        var provider = new HotJobAuthStateProvider(new AuthSession(), Tokens());

        Assert.False(provider.SignIn(Relayed(foreign, user.Id, user.Email!, AppRoles.Admin)));
    }

    [Fact]
    public void SignIn_ExpiredOrStamplessToken_IsRefused()
    {
        var provider = new HotJobAuthStateProvider(new AuthSession(), Tokens());

        var expired = Handcrafted(DateTime.UtcNow.AddHours(-2), DateTime.UtcNow.AddMinutes(-30), includeStamp: true);
        var stampless = Handcrafted(DateTime.UtcNow, DateTime.UtcNow.AddMinutes(30), includeStamp: false);

        Assert.False(provider.SignIn(Relayed(expired, "user-1", "user@example.com", AppRoles.Candidate)));
        Assert.False(provider.SignIn(Relayed(stampless, "user-1", "user@example.com", AppRoles.Candidate)));
    }

    [Fact]
    public async Task RefreshIdentity_UpdatesNameAndEmailClaims()
    {
        var user = User(email: "old@example.com");
        var session = new AuthSession();
        var provider = new HotJobAuthStateProvider(session, Tokens());
        Assert.True(provider.SignIn(Relayed(IssueFor(user, AppRoles.Candidate), user.Id, user.Email!, AppRoles.Candidate)));

        provider.RefreshIdentity("New Name", "new@example.com");

        var after = await provider.GetAuthenticationStateAsync();
        Assert.Equal("New Name", after.User.Identity?.Name);
        Assert.Equal("new@example.com", after.User.FindFirst(ClaimTypes.Email)?.Value);
        Assert.True(session.IsAuthenticated);
    }

    [Fact]
    public async Task RefreshIdentity_Anonymous_DoesNothing()
    {
        var session = new AuthSession();
        var provider = new HotJobAuthStateProvider(session, Tokens());

        provider.RefreshIdentity("New Name", "new@example.com");

        var state = await provider.GetAuthenticationStateAsync();
        Assert.False(state.User.Identity?.IsAuthenticated ?? false);
    }

    private static string Handcrafted(DateTime notBefore, DateTime expires, bool includeStamp)
    {
        var claims = new List<Claim>
        {
            new(JwtRegisteredClaimNames.Sub, "user-1"),
            new(JwtRegisteredClaimNames.Email, "user@example.com"),
            new(ClaimTypes.Role, AppRoles.Candidate)
        };
        if (includeStamp)
            claims.Add(new Claim(SessionStamp.ClaimType, SessionStamp.Fingerprint("stamp-1")));

        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(Secret));
        var token = new JwtSecurityToken(Issuer, Audience, claims, notBefore, expires,
            new SigningCredentials(key, SecurityAlgorithms.HmacSha256));
        return new JwtSecurityTokenHandler().WriteToken(token);
    }
}
