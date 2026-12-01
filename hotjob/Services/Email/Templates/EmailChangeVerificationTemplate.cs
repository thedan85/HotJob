using System.Globalization;

namespace hotjob.Services.Email.Templates;

public static class EmailChangeVerificationTemplate
{
    public static EmailTemplate Render(string code, DateTimeOffset expiresAt)
    {
        var expiry = expiresAt.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss.fff 'UTC'", CultureInfo.InvariantCulture);
        return new("Your HotJob email change code", EmailLayout.RenderWithoutAction(new EmailLayoutContent(
            Preheader: "Your HotJob email change verification code.",
            Eyebrow: "Account security",
            Heading: "Verify your new email",
            Paragraphs:
            [
                "A change to your HotJob account email was requested.",
                "Enter this code in your authenticated HotJob Profile to confirm the change."
            ],
            ActionLabel: "", ActionUrl: "",
            HighlightText: code,
            ExpiryText: $"This code expires at {expiry}.",
            SecurityNotice: "Never share this code with anyone. If you did not request this change, ignore this email.",
            FooterNote: "You received this email because an email change was requested for a HotJob account.")));
    }
}
