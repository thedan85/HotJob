using hotjob.Services.Authentication;

namespace hotjob.Tests;

public sealed class HotJobAuthStateProviderTests
{
    private static AuthTokens Tokens(
        string? displayName,
        string email = "user@example.com",
        string userId = "user-1") => new(
        "access",
        DateTime.UtcNow.AddMinutes(60),
        string.Empty,
        DateTime.UtcNow,
        userId,
        email,
        ["Candidate"])
    {
        DisplayName = displayName
    };

    [Fact]
    public async Task RefreshIdentity_UpdatesNameAndEmailClaims()
    {
        var session = new AuthSession();
        var provider = new HotJobAuthStateProvider(session);
        provider.SignIn(Tokens("Old Name", "old@example.com"));

        provider.RefreshIdentity("New Name", "new@example.com");

        var after = await provider.GetAuthenticationStateAsync();
        Assert.Equal("New Name", after.User.Identity?.Name);
        Assert.Equal("new@example.com", after.User.FindFirst(System.Security.Claims.ClaimTypes.Email)?.Value);
        Assert.True(session.IsAuthenticated);
    }

    [Fact]
    public async Task RefreshIdentity_Anonymous_DoesNothing()
    {
        var session = new AuthSession();
        var provider = new HotJobAuthStateProvider(session);

        provider.RefreshIdentity("New Name", "new@example.com");

        var state = await provider.GetAuthenticationStateAsync();
        Assert.False(state.User.Identity?.IsAuthenticated ?? false);
    }

    [Fact]
    public async Task SignOut_ClearsTokensAndNotifiesAnonymousState()
    {
        var session = new AuthSession();
        var provider = new HotJobAuthStateProvider(session);
        provider.SignIn(Tokens("Candidate"));
        Task<Microsoft.AspNetCore.Components.Authorization.AuthenticationState>? notification = null;
        provider.AuthenticationStateChanged += state => notification = state;

        provider.SignOut();

        Assert.Null(session.Tokens);
        Assert.False(session.IsAuthenticated);
        Assert.False((await provider.GetAuthenticationStateAsync()).User.Identity?.IsAuthenticated);
        Assert.NotNull(notification);
        Assert.False((await notification).User.Identity?.IsAuthenticated);
    }

    [Fact]
    public async Task TrySignOutUser_ClearsOnlyMatchingIdentityAndNotifiesOnce()
    {
        var session = new AuthSession();
        var provider = new HotJobAuthStateProvider(session);
        provider.SignIn(Tokens("Candidate", userId: "user-1"));
        var notifications = 0;
        provider.AuthenticationStateChanged += _ => notifications++;

        Assert.False(provider.TrySignOutUser("user-2"));
        Assert.True(session.IsAuthenticated);
        Assert.Equal(0, notifications);

        Assert.True(provider.TrySignOutUser("user-1"));
        Assert.False(session.IsAuthenticated);
        Assert.False((await provider.GetAuthenticationStateAsync()).User.Identity!.IsAuthenticated);
        Assert.Equal(1, notifications);
    }

    [Fact]
    public async Task TrySignOutUser_ReplacedIdentitySurvivesOlderRequest()
    {
        var session = new AuthSession();
        var provider = new HotJobAuthStateProvider(session);
        provider.SignIn(Tokens("First", userId: "user-1"));
        provider.SignIn(Tokens("Second", userId: "user-2"));

        Assert.False(provider.TrySignOutUser("user-1"));

        var state = await provider.GetAuthenticationStateAsync();
        Assert.True(state.User.Identity!.IsAuthenticated);
        Assert.Equal("user-2", state.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value);
    }
}
