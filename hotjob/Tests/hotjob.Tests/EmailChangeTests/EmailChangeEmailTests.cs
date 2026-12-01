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
        await email.SendCodeAsync("new@example.test", "012345", default);
        Assert.Contains("012345", sender.Messages[0].Body);
        Assert.DoesNotContain("href=", sender.Messages[0].Body);
        await email.SendNotificationAsync("old@example.test", default);
        Assert.DoesNotContain("012345", sender.Messages[1].Body);
        Assert.Equal("old@example.test", sender.Messages[1].To);
    }

    [Fact]
    public async Task DevelopmentLoggingSenderCannotReceiveOtp()
    {
        var sender = new DevelopmentEmailSender(new DevelopmentEnvironment(), NullLogger<DevelopmentEmailSender>.Instance);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new EmailChangeEmail(sender).SendCodeAsync("new@example.test", "012345", default));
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
