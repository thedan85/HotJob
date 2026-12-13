namespace hotjob.Services.Account.EmailVerification;

public static class EmailVerificationLink
{
    // The caller supplies a base validated by PublicBaseUrlProvider.
    // Credentials ride in the fragment so they never reach server logs.
    public static string Build(string baseUrl, string userId, string token, string? newEmail = null)
    {
        var url = new Uri(new Uri(baseUrl.TrimEnd('/') + "/"), "confirm-email").AbsoluteUri;
        var fragment = $"#userId={Uri.EscapeDataString(userId)}&token={Uri.EscapeDataString(token)}";
        if (newEmail is not null) fragment += $"&newEmail={Uri.EscapeDataString(newEmail)}";
        return url + fragment;
    }
}
