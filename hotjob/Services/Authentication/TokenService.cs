using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using hotjob.Models.Users;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace hotjob.Services.Authentication;

public interface ITokenService
{
    /// <summary>Creates a signed access JWT. Outputs its UTC expiry.</summary>
    string CreateAccessToken(ApplicationUser user, IList<string> roles, out DateTime expiresAtUtc);

    /// <summary>Generates a 256-bit random refresh token (base64url).</summary>
    string GenerateRefreshToken();

    /// <summary>SHA-256 hex of a raw refresh token. Only hashes are persisted.</summary>
    string HashToken(string token);

    /// <summary>
    /// The claims of an access token this server issued and that is still valid (signature, issuer,
    /// audience, lifetime), or <c>null</c> for anything else.
    /// </summary>
    ClaimsPrincipal? ValidateAccessToken(string? accessToken);
}

public sealed class TokenService(IOptions<JwtOptions> options, TimeProvider? timeProvider = null) : ITokenService
{
    private readonly JwtOptions _options = options.Value;
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    public string CreateAccessToken(ApplicationUser user, IList<string> roles, out DateTime expiresAtUtc)
    {
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        expiresAtUtc = now.AddMinutes(_options.EffectiveAccessTokenMinutes);

        var claims = new List<Claim>
        {
            new(JwtRegisteredClaimNames.Sub, user.Id),
            new(ClaimTypes.NameIdentifier, user.Id),
            new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N")),
            new(JwtRegisteredClaimNames.Email, user.Email ?? string.Empty),
            new(SessionStamp.ClaimType, SessionStamp.Fingerprint(user.SecurityStamp))
        };
        claims.AddRange(roles.Select(role => new Claim(ClaimTypes.Role, role)));

        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(_options.SecretKey));
        var token = new JwtSecurityToken(
            issuer: _options.Issuer,
            audience: _options.Audience,
            claims: claims,
            notBefore: now,
            expires: expiresAtUtc,
            signingCredentials: new SigningCredentials(key, SecurityAlgorithms.HmacSha256));
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    public ClaimsPrincipal? ValidateAccessToken(string? accessToken)
    {
        if (string.IsNullOrWhiteSpace(accessToken))
            return null;

        try
        {
            return new JwtSecurityTokenHandler().ValidateToken(accessToken, JwtValidation.Parameters(_options), out _);
        }
        catch (Exception exception) when (exception is SecurityTokenException or ArgumentException)
        {
            return null;
        }
    }

    public string GenerateRefreshToken() => Base64UrlEncode(RandomNumberGenerator.GetBytes(32));

    public string HashToken(string token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();
    }

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
