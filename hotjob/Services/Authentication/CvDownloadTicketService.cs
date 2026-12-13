using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;

namespace hotjob.Services.Authentication;

/// <summary>
/// Mints and validates short-lived single-file CV download tickets. A ticket
/// is an HMAC over (audience, user, candidate, file key, expiry, session-stamp
/// fingerprint) with a domain-separated key; it authorizes nothing else, and
/// the stamp binding revokes it when the session ends.
/// </summary>
public sealed class CvDownloadTicketService(IOptions<JwtOptions> jwtOptions, TimeProvider timeProvider)
{
    public const string Audience = "cv-download";
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(60);

    private const string KeyDomain = "cv-download-v1|";

    private readonly byte[] signingKey = SHA256.HashData(
        Encoding.UTF8.GetBytes(KeyDomain + jwtOptions.Value.SecretKey));

    /// <summary>Mints a ticket for one stored file key.</summary>
    public string Mint(string userId, string? stampFingerprint, int candidateId, string fileKey)
    {
        var expiry = timeProvider.GetUtcNow().Add(Lifetime).ToUnixTimeSeconds();
        var payload = string.Join('\n', Audience, userId, candidateId.ToString(), fileKey, expiry.ToString(), stampFingerprint ?? string.Empty);
        return Base64Url(payload) + "." + Base64Url(Sign(payload));
    }

    /// <summary>Builds the download URL for a stored CV file key with a fresh ticket appended.</summary>
    public string UrlFor(string? userId, string? stampFingerprint, string? relativeUrl)
    {
        if (string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(relativeUrl))
            return relativeUrl ?? string.Empty;

        const string prefix = "/uploads/cv/";
        if (!relativeUrl.StartsWith(prefix, StringComparison.Ordinal))
            return relativeUrl;
        var remainder = relativeUrl[prefix.Length..];
        var slash = remainder.IndexOf('/');
        if (slash <= 0 || !int.TryParse(remainder[..slash], out var candidateId))
            return relativeUrl;

        var separator = relativeUrl.Contains('?') ? "&" : "?";
        return relativeUrl + separator + "ticket=" + Uri.EscapeDataString(Mint(userId, stampFingerprint, candidateId, relativeUrl));
    }

    /// <summary>Validates signature, audience, expiry and the exact candidate/file binding.</summary>
    public bool TryValidate(string? ticket, int candidateId, string fileKey, out string userId, out string? stampFingerprint)
    {
        userId = string.Empty;
        stampFingerprint = null;
        if (string.IsNullOrWhiteSpace(ticket))
            return false;

        var parts = ticket.Split('.');
        if (parts.Length != 2)
            return false;

        byte[] payloadBytes;
        byte[] signature;
        try
        {
            payloadBytes = Base64UrlDecode(parts[0]);
            signature = Base64UrlDecode(parts[1]);
        }
        catch (FormatException)
        {
            return false;
        }

        var expected = Sign(Encoding.UTF8.GetString(payloadBytes));
        if (!CryptographicOperations.FixedTimeEquals(expected, signature))
            return false;

        var fields = Encoding.UTF8.GetString(payloadBytes).Split('\n');
        if (fields.Length != 6 || fields[0] != Audience)
            return false;
        if (!int.TryParse(fields[2], out var boundCandidateId) || boundCandidateId != candidateId)
            return false;
        if (!string.Equals(fields[3], fileKey, StringComparison.Ordinal))
            return false;
        if (!long.TryParse(fields[4], out var expiryUnix)
            || expiryUnix <= timeProvider.GetUtcNow().ToUnixTimeSeconds())
            return false;

        userId = fields[1];
        stampFingerprint = fields[5].Length == 0 ? null : fields[5];
        return userId.Length > 0;
    }

    private byte[] Sign(string payload)
    {
        using var hmac = new HMACSHA256(signingKey);
        return hmac.ComputeHash(Encoding.UTF8.GetBytes(payload));
    }

    private static string Base64Url(string text) => Base64Url(Encoding.UTF8.GetBytes(text));

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] Base64UrlDecode(string value)
    {
        var base64 = value.Replace('-', '+').Replace('_', '/');
        base64 = base64.PadRight(base64.Length + ((4 - base64.Length % 4) % 4), '=');
        return Convert.FromBase64String(base64);
    }
}