using hotjob.Services.Email;

namespace hotjob.Services.Account.EmailChange;

public sealed class EmailChangeEmail(IEmailSender sender)
{
    public Task SendCodeAsync(string destination, string code, CancellationToken ct)
    {
        // These senders either log bodies or silently discard messages.
        if (sender is DevelopmentEmailSender or NotConfiguredEmailSender)
            throw new InvalidOperationException("Secure email delivery is unavailable.");
        if (code.Length != 6 || code.Any(c => c is < '0' or > '9'))
            throw new ArgumentException("Invalid code.", nameof(code));
        return sender.SendAsync(destination, "Your HotJob email change code",
            $"<p>Your HotJob email change code is <strong>{code}</strong>.</p><p>It expires in 10 minutes. Do not share it.</p>", ct);
    }

    public Task SendNotificationAsync(string oldAddress, CancellationToken ct) =>
        sender.SendAsync(oldAddress, "Your HotJob email has changed",
            "<p>The email address on your HotJob account has been changed. If you did not make this change, contact support.</p>", ct);
}
