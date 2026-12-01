namespace hotjob.Services.Account.PasswordRecovery;

public sealed class PasswordResetLink(hotjob.Services.Email.PublicBaseUrlProvider publicBaseUrl)
{
    public string? ResolveBaseUrl(string fallback) => publicBaseUrl.Resolve(fallback);

    public static string Build(string baseUrl, string email, string token) =>
        new Uri(new Uri(baseUrl.TrimEnd('/') + "/"), "reset-password").AbsoluteUri +
        $"?email={Uri.EscapeDataString(email)}&token={Uri.EscapeDataString(token)}";
}
