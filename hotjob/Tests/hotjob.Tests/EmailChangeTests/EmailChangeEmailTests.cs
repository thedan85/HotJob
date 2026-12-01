using hotjob.Services.Account.EmailChange;
using hotjob.Services.Email;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace hotjob.Tests.EmailChangeTests;

public sealed class EmailChangeEmailTests
{
    [Fact]
    public async Task CodeMessageHasNoLinkAndNotificationContainsNoCode()
    {
        var sender = new CaptureSender();
        var email = new EmailChangeEmail(sender);
        var expiry = new DateTimeOffset(2030, 1, 2, 3, 4, 5, TimeSpan.Zero);
        await email.SendCodeAsync("new@example.test", "012345", expiry, default);
        Assert.Contains("012345", sender.Messages[0].Body);
        Assert.DoesNotContain("href=", sender.Messages[0].Body);
        Assert.Contains("Verify your new email", sender.Messages[0].Body);
        Assert.Contains("2030-01-02 03:04:05", sender.Messages[0].Body);
        Assert.Contains("Profile", sender.Messages[0].Body);
        Assert.Contains("never share", sender.Messages[0].Body, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ignore", sender.Messages[0].Body, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("#0E3B2E", sender.Messages[0].Body);
        Assert.Contains("#F7F6F2", sender.Messages[0].Body);
        await email.SendNotificationAsync("old@example.test", "new@example.test", default);
        Assert.DoesNotContain("012345", sender.Messages[1].Body);
        Assert.Equal("old@example.test", sender.Messages[1].To);
        Assert.Contains("Your email has changed", sender.Messages[1].Body);
        Assert.Contains("old@example.test", sender.Messages[1].Body);
        Assert.Contains("n***@example.test", sender.Messages[1].Body);
        Assert.DoesNotContain("new@example.test", sender.Messages[1].Body);
        Assert.DoesNotContain("contact support", sender.Messages[1].Body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DevelopmentLoggingSenderCannotReceiveOtp()
    {
        var sender = new DevelopmentEmailSender(new DevelopmentEnvironment(), NullLogger<DevelopmentEmailSender>.Instance);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new EmailChangeEmail(sender).SendCodeAsync("new@example.test", "012345", DateTimeOffset.UtcNow, default));
    }

    [Fact]
    public async Task NotificationEncodesUntrustedAddressesAndMasksShortLocalParts()
    {
        var sender = new CaptureSender();
        await new EmailChangeEmail(sender).SendNotificationAsync(
            "old+<script>@example.test", "x@<img>.test", default);
        var html = Assert.Single(sender.Messages).Body;
        Assert.Contains("old+&lt;script&gt;@example.test", html);
        Assert.Contains("*@&lt;img&gt;.test", html);
        Assert.DoesNotContain("<script>", html);
        Assert.DoesNotContain("<img>", html);
        Assert.DoesNotContain("x@&lt;img&gt;", html);
    }

    private sealed class CaptureSender : IEmailSender
    {
        public List<(string To, string Body)> Messages { get; } = [];
        public Task SendAsync(string to, string subject, string htmlBody, CancellationToken ct = default)
        {
            Messages.Add((to, htmlBody));
            return Task.CompletedTask;
        }
    }

    private sealed class DevelopmentEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Development";
        public string ApplicationName { get; set; } = "Tests";
        public string ContentRootPath { get; set; } = "";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
