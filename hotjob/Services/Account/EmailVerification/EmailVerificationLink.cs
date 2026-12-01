using Microsoft.AspNetCore.WebUtilities;

namespace hotjob.Services.Account.EmailVerification;

public static class EmailVerificationLink
{
    // The caller supplies a base validated by PublicBaseUrlProvider.
    public static string Build(string baseUrl, string userId, string token, string? newEmail = null)
    {
        var url = new Uri(new Uri(baseUrl.TrimEnd('/') + "/"), "confirm-email").AbsoluteUri;
        var values = new Dictionary<string, string?> { ["userId"] = userId, ["token"] = token };
        if (newEmail is not null) values["newEmail"] = newEmail;
        return QueryHelpers.AddQueryString(url, values);
    }
}
