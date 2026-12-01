namespace hotjob.Services.Email.Templates;

public static class EmailChangeNotificationTemplate
{
    public static EmailTemplate Render(string oldAddress, string newAddress)
    {
        var at = newAddress.LastIndexOf('@');
        var masked = at <= 0 || at == newAddress.Length - 1
            ? "***"
            : (at == 1 ? "*" : newAddress[..1] + "***") + newAddress[at..];
        return new("Your HotJob email has changed", EmailLayout.RenderWithoutAction(new EmailLayoutContent(
            Preheader: "The registered email for your HotJob account has changed.",
            Eyebrow: "Account security",
            Heading: "Your email has changed",
            Paragraphs:
            [
                "The registered email address on your HotJob account has been updated.",
                $"Previous email: {oldAddress}",
                $"New email: {masked}"
            ],
            ActionLabel: "", ActionUrl: "",
            SecurityNotice: "If you did not make this change, your account may be at risk. Secure your email account and change your HotJob password if you can still sign in.",
            FooterNote: "You received this security notification because this was the previous email address on a HotJob account.")));
    }
}
