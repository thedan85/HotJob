using System.ComponentModel.DataAnnotations;

namespace hotjob.DTOs.Authentication;

public sealed class LoginRequest
{
    [Required, EmailAddress, MaxLength(256)]
    public string Email { get; set; } = string.Empty;

    [Required, MaxLength(100)]
    public string Password { get; set; } = string.Empty;
}

public sealed class RefreshRequest
{
    /// <summary>Fallback when the refresh cookie is absent (non-browser clients).</summary>
    [MaxLength(256)]
    public string? RefreshToken { get; set; }
}

/// <summary>Login/refresh response body. The refresh token itself travels only in the HttpOnly cookie.</summary>
public sealed record AuthResponse(
    string AccessToken,
    DateTime AccessTokenExpiresAtUtc,
    string UserId,
    string Email,
    IReadOnlyList<string> Roles,
    string? DisplayName = null);

/// <summary>
/// Optional-session probe body (<c>GET /api/auth/session</c>). Always returned with 200 so
/// anonymous browser page loads do not produce expected-401 console errors (defect D6):
/// <c>Authenticated:false</c> means anonymous (or expired/revoked/disabled) with no failure
/// reason exposed; when true, <c>Session</c> carries the same body as <c>GET /api/auth/me</c>.
/// The refresh token itself travels only in the HttpOnly cookie and is never present here.
/// </summary>
public sealed record SessionResponse(bool Authenticated, AuthResponse? Session = null);
