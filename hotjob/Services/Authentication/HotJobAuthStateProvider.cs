using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;

namespace hotjob.Services.Authentication;

public sealed class AuthSession
{
    public AuthTokens? Tokens { get; private set; }

    public bool IsAuthenticated => Tokens is not null;

    public void SetTokens(AuthTokens tokens) => Tokens = tokens;

    public void Clear() => Tokens = null;
}

public sealed class HotJobAuthStateProvider(AuthSession session, ITokenService tokenService) : AuthenticationStateProvider
{
    private static readonly ClaimsPrincipal Anonymous = new(new ClaimsIdentity());

    public override Task<AuthenticationState> GetAuthenticationStateAsync() =>
        Task.FromResult(new AuthenticationState(CreatePrincipal(session.Tokens)));

    /// <summary>
    /// Signs the circuit in with tokens the browser relayed from the auth API. The browser is not
    /// trusted: the access token must be one this server issued and still valid, and the user id,
    /// email, roles and stamp fingerprint are read from it, never from the relayed fields (only
    /// the display name is taken as given). Returns <c>false</c> and leaves the circuit as it was
    /// for anything else.
    /// </summary>
    public bool SignIn(AuthTokens tokens)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        var principal = tokenService.ValidateAccessToken(tokens.AccessToken);
        if (principal is null)
            return false;

        var userId = principal.FindFirstValue(ClaimTypes.NameIdentifier) ?? principal.FindFirstValue(JwtRegisteredClaimNames.Sub);
        var email = principal.FindFirstValue(ClaimTypes.Email) ?? principal.FindFirstValue(JwtRegisteredClaimNames.Email);
        var stamp = principal.FindFirstValue(SessionStamp.ClaimType);
        if (string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(stamp))
            return false;

        var roles = principal.FindAll(ClaimTypes.Role)
            .Select(claim => claim.Value)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var expiresAtUtc = long.TryParse(principal.FindFirstValue(JwtRegisteredClaimNames.Exp), out var exp)
            ? DateTimeOffset.FromUnixTimeSeconds(exp).UtcDateTime
            : tokens.AccessTokenExpiresAtUtc;

        session.SetTokens(new AuthTokens(
            tokens.AccessToken,
            expiresAtUtc,
            string.Empty,
            tokens.RefreshTokenExpiresAtUtc,
            userId,
            email,
            roles)
        {
            DisplayName = tokens.DisplayName,
            StampFingerprint = stamp
        });
        NotifyAuthenticationStateChanged(GetAuthenticationStateAsync());
        return true;
    }

    public void SignOut()
    {
        session.Clear();
        NotifyAuthenticationStateChanged(GetAuthenticationStateAsync());
    }

    /// <summary>Updates the display name and email after a server-side profile change. Not for browser data.</summary>
    public void RefreshIdentity(string? displayName, string email)
    {
        var current = session.Tokens;
        if (current is null) return;
        session.SetTokens(current with { Email = email, DisplayName = displayName });
        NotifyAuthenticationStateChanged(GetAuthenticationStateAsync());
    }

    private static ClaimsPrincipal CreatePrincipal(AuthTokens? tokens)
    {
        if (tokens is null)
        {
            return Anonymous;
        }

        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, tokens.UserId),
            new(ClaimTypes.Name, tokens.DisplayName ?? tokens.Email),
            new(ClaimTypes.Email, tokens.Email)
        };
        claims.AddRange(tokens.Roles.Select(role => new Claim(ClaimTypes.Role, role)));

        return new ClaimsPrincipal(new ClaimsIdentity(claims, "HotJobToken"));
    }
}
