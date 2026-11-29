using System.Security.Cryptography;
using System.Text;

namespace hotjob.Services.Authentication;

/// <summary>
/// Ties a session to the account's Identity security stamp. Access tokens carry a one-way
/// fingerprint of the stamp; when the stamp rotates (password reset or change, email change,
/// account lock, data erasure) every token and Blazor circuit minted before stops validating.
/// </summary>
public static class SessionStamp
{
    /// <summary>Access-token claim holding <see cref="Fingerprint"/> of the user's security stamp.</summary>
    public const string ClaimType = "hj_sst";

    /// <summary>Short SHA-256 fingerprint, so tokens never expose the stamp itself.</summary>
    public static string Fingerprint(string? securityStamp)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(securityStamp ?? string.Empty));
        return Convert.ToHexString(hash, 0, 16).ToLowerInvariant();
    }

    /// <summary>True when <paramref name="fingerprint"/> was taken from the current <paramref name="securityStamp"/>.</summary>
    public static bool Matches(string? fingerprint, string? securityStamp) =>
        !string.IsNullOrEmpty(fingerprint)
        && CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(fingerprint),
            Encoding.ASCII.GetBytes(Fingerprint(securityStamp)));
}
