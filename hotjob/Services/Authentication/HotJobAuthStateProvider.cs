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

public sealed class HotJobAuthStateProvider(AuthSession session) : AuthenticationStateProvider
{
    private static readonly ClaimsPrincipal Anonymous = new(new ClaimsIdentity());

    public override Task<AuthenticationState> GetAuthenticationStateAsync() =>
        Task.FromResult(new AuthenticationState(CreatePrincipal(session.Tokens)));

    public void SignIn(AuthTokens tokens)
    {
        session.SetTokens(tokens);
        NotifyAuthenticationStateChanged(GetAuthenticationStateAsync());
    }

    public void SignOut()
    {
        session.Clear();
        NotifyAuthenticationStateChanged(GetAuthenticationStateAsync());
    }

    /// <summary>Captures the current session identity and revision before async work.</summary>
    public AuthSessionSnapshot CaptureSession() => session.Capture();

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
