using hotjob.Services.Account.EmailVerification;
using hotjob.Services.Account.PasswordRecovery;
using hotjob.Tests.PasswordRecoveryTests;
using Microsoft.Extensions.Logging;
using hotjob.Tests.Support;

namespace hotjob.Tests.EmailVerificationTests;

public sealed class VerificationResendTests
{
    [Fact]
    public void RequestsHaveGenericResponseAndEnforceEmailAndIpBudgets()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var queue = new VerificationResendQueue();
        var service = new VerificationResendService(queue, new PasswordResetRateLimiter(clock),
            PublicBaseUrlTests.Create("https://example.test"));
        var first = service.Request("unconfirmed@example.test", "192.0.2.1");
        var second = service.Request("UNCONFIRMED@example.test", "192.0.2.2");
        var unknown = service.Request("unknown@example.test", "192.0.2.3");
        Assert.Equal(first, second);
        Assert.Equal(first, unknown);
        Assert.True(queue.TryRead(out var one));
        Assert.Equal("unconfirmed@example.test", one!.Email);
        Assert.True(queue.TryRead(out var two));
        Assert.Equal("unknown@example.test", two!.Email);
        Assert.False(queue.TryRead(out _));
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(first, service.Request("unconfirmed@example.test", "192.0.2.2"));
        Assert.True(queue.TryRead(out _));
    }

    [Fact]
    public void Request_QueueFull_LogsDroppedEnqueue()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var queue = new VerificationResendQueue();
        var log = new RecordingLogger<VerificationResendService>();
        var service = new VerificationResendService(queue, new PasswordResetRateLimiter(clock),
            PublicBaseUrlTests.Create("https://example.test"), log);
        for (var i = 0; i < 100; i++) queue.TryEnqueue(new("full@example.test", "https://example.test"));

        var notice = service.Request("valid@example.test", "192.0.2.9");

        Assert.Equal(VerificationResendService.Notice, notice);
        Assert.Contains(log.Messages, message => message.Contains("queue full", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(LogLevel.Warning, log.Levels);
        Assert.DoesNotContain("valid@example.test", log.Text);
    }

    [Fact]
    public void ResendIpBudgetStopsAfterTenAttemptsAndRecovers()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var queue = new VerificationResendQueue();
        var service = new VerificationResendService(queue, new PasswordResetRateLimiter(clock),
            PublicBaseUrlTests.Create("https://example.test"));
        for (var i = 0; i < 10; i++)
            service.Request($"candidate{i}@example.test", "192.0.2.1");
        service.Request("blocked@example.test", "192.0.2.1");
        for (var i = 0; i < 10; i++) Assert.True(queue.TryRead(out _));
        Assert.False(queue.TryRead(out _));
        clock.Advance(TimeSpan.FromMinutes(10));
        service.Request("allowed@example.test", "192.0.2.1");
        Assert.True(queue.TryRead(out _));
    }
}
