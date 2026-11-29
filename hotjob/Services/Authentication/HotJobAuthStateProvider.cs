using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;

namespace hotjob.Services.Authentication;

public sealed class AuthSession
{
    private readonly object gate = new();
    private AuthTokens? tokens;

    public AuthTokens? Tokens
    {
        get { lock (gate) return tokens; }
    }

    public bool IsAuthenticated => Tokens is not null;

    public void SetTokens(AuthTokens value)
    {
        lock (gate) tokens = value;
    }

    public void Clear()
    {
        lock (gate) tokens = null;
    }

    // Check and clear share one critical section so a sign-in cannot land between them.
    internal bool TryClearIfUser(string userId)
    {
        lock (gate)
        {
            if (!string.Equals(tokens?.UserId, userId, StringComparison.Ordinal)) return false;
            tokens = null;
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

    /// <summary>
    /// Clears the session only while it still belongs to <paramref name="userId"/>, so a
    /// late notification refresh cannot sign out a newer identity.
    /// </summary>
    public bool TrySignOutUser(string userId)
    {
        if (!session.TryClearIfUser(userId)) return false;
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
