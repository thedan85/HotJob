using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;

namespace hotjob.Services.Authentication;

/// <summary>Identity and revision captured together before asynchronous work.</summary>
public readonly record struct AuthSessionSnapshot(string? UserId, long Revision);

public sealed class AuthSession
{
    private readonly object gate = new();
    private AuthTokens? tokens;
    private long revision;

    public AuthTokens? Tokens
    {
        get { lock (gate) return tokens; }
    }

    public bool IsAuthenticated => Tokens is not null;

    public void SetTokens(AuthTokens tokens)
    {
        lock (gate)
        {
            this.tokens = tokens;
            revision++;
        }
    }

    public void Clear()
    {
        lock (gate)
        {
            tokens = null;
            revision++;
        }
    }

    internal AuthSessionSnapshot Capture()
    {
        lock (gate) return new AuthSessionSnapshot(tokens?.UserId, revision);
    }

    // Tokens + snapshot in ONE locked read: no replacement can slip between them.
    internal (AuthTokens? Tokens, AuthSessionSnapshot Snapshot) CaptureTokens()
    {
        lock (gate) return (tokens, new AuthSessionSnapshot(tokens?.UserId, revision));
    }

    // Revision distinguishes a new session for the same user from the captured one.
    internal bool TryClear(AuthSessionSnapshot snapshot)
    {
        lock (gate)
        {
            if (revision != snapshot.Revision
                || !string.Equals(tokens?.UserId, snapshot.UserId, StringComparison.Ordinal))
                return false;
            tokens = null;
            revision++;
            return true;
        }
    }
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

    /// <summary>Captures the current session identity and revision before async work.</summary>
    public AuthSessionSnapshot CaptureSession() => session.Capture();

    /// <summary>Atomically captures current tokens with their session snapshot.</summary>
    public (AuthTokens? Tokens, AuthSessionSnapshot Snapshot) CaptureSessionTokens() => session.CaptureTokens();

    /// <summary>
    /// Clears only the exact captured session, so a late refresh cannot erase a replacement
    /// session even when the same user signed back in.
    /// </summary>
    public bool TrySignOutSession(AuthSessionSnapshot snapshot)
    {
        if (!session.TryClear(snapshot)) return false;
        NotifyAuthenticationStateChanged(GetAuthenticationStateAsync());
        return true;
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
