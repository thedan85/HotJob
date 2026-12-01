using hotjob.Services.Email;
using hotjob.Services.Email.Templates;

namespace hotjob.Services.Account.EmailChange;

public sealed class EmailChangeEmail(IEmailSender sender)
{
    public Task SendCodeAsync(string destination, string code, DateTimeOffset expiresAt, CancellationToken ct)
    {
        // These senders either log bodies or silently discard messages.
        if (sender is DevelopmentEmailSender or NotConfiguredEmailSender)
            throw new InvalidOperationException("Secure email delivery is unavailable.");
        if (code.Length != 6 || code.Any(c => c is < '0' or > '9'))
            throw new ArgumentException("Invalid code.", nameof(code));
        var message = EmailChangeVerificationTemplate.Render(code, expiresAt);
        return sender.SendAsync(destination, message.Subject, message.Html, ct);
    }

    public Task SendNotificationAsync(string oldAddress, string newAddress, CancellationToken ct)
    {
        var message = EmailChangeNotificationTemplate.Render(oldAddress, newAddress);
        return sender.SendAsync(oldAddress, message.Subject, message.Html, ct);
    }
}
