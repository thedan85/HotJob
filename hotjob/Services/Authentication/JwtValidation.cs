using System.Text;
using Microsoft.IdentityModel.Tokens;

namespace hotjob.Services.Authentication;

/// <summary>
/// The one definition of a valid HotJob access token, shared by the JWT bearer middleware and by
/// Blazor circuits that receive tokens relayed through the browser, so the two cannot drift apart.
/// </summary>
public static class JwtValidation
{
    public static TokenValidationParameters Parameters(string secretKey, string? issuer, string? audience) => new()
    {
        ValidateIssuerSigningKey = true,
        IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secretKey)),
        ValidateIssuer = true,
        ValidIssuer = issuer,
        ValidateAudience = true,
        ValidAudience = audience,
        ValidateLifetime = true,
        ClockSkew = TimeSpan.FromMinutes(1)
    };

    public static TokenValidationParameters Parameters(JwtOptions options) =>
        Parameters(options.SecretKey, options.Issuer, options.Audience);
}
