namespace hotjob.Services.Email;

/// <summary>One policy for public links; request origins are a local-development fallback only.</summary>
public sealed class PublicBaseUrlProvider(
    IConfiguration configuration, IHostEnvironment environment, ILogger<PublicBaseUrlProvider> logger)
{
    public string? Resolve(string? requestOrigin = null)
    {
        var configured = configuration["App:BaseUrl"];
        var missing = configured is null;
        var development = environment.IsDevelopment();
        var candidate = missing ? requestOrigin : configured;
        if ((!missing || development) && TryNormalize(candidate, development, missing, out var result))
            return result;

        logger.LogWarning("Email link skipped: App:BaseUrl is missing or invalid");
        return null;
    }

    private static bool TryNormalize(string? value, bool development, bool originOnly, out string? result)
    {
        result = null;
        if (string.IsNullOrWhiteSpace(value) || value.Any(char.IsControl) || value.Contains('\\') ||
            !Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) ||
            string.IsNullOrEmpty(uri.Host) || !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            return false;
        // Uri canonicalizes abbreviated/numeric IPv4 forms; allow only the
        // literal loopback hostnames requested by the application policy.
        var input = value.Trim();
        var authority = input[(input.IndexOf("://", StringComparison.Ordinal) + 3)..]
            .Split('/', '?', '#')[0];
        var host = authority.Split(':')[0];
        var local = host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host == "127.0.0.1";
        if (originOnly && !local) return false;
        if (uri.Scheme != Uri.UriSchemeHttps &&
            !(development && local && uri.Scheme == Uri.UriSchemeHttp)) return false;
        // Preserve configured application path bases. Fallback is strictly an origin.
        result = originOnly ? uri.GetLeftPart(UriPartial.Authority) : uri.AbsoluteUri.TrimEnd('/');
        return true;
    }
}
