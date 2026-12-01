using hotjob.Services.Email;
using hotjob.Tests.PasswordRecoveryTests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace hotjob.Tests.EmailVerificationTests;

public sealed class PublicBaseUrlTests
{
    [Theory]
    [InlineData("https://sample.ngrok-free.app/", "Production", "http://localhost:5168/", "https://sample.ngrok-free.app")]
    [InlineData("http://localhost:5168/", "Development", "https://sample.ngrok-free.app/", "http://localhost:5168")]
    [InlineData("http://127.0.0.1:5168", "Development", "https://sample.ngrok-free.app/", "http://127.0.0.1:5168")]
    [InlineData("http://localhost:5168", "Production", "http://localhost:5168", null)]
    [InlineData("http://example.com", "Development", "http://localhost:5168", null)]
    [InlineData("http://example.com", "Production", "http://localhost:5168", null)]
    [InlineData(null, "Development", "http://localhost:5168/path", "http://localhost:5168")]
    [InlineData(null, "Development", "http://127.0.0.1:5168/", "http://127.0.0.1:5168")]
    [InlineData(null, "Development", "https://sample.ngrok-free.app/", null)]
    [InlineData(null, "Production", "https://localhost:5168/", null)]
    [InlineData(null, "Staging", "http://localhost:5168/", null)]
    [InlineData("https://example.test/app/", "Production", "http://evil.test", "https://example.test/app")]
    [InlineData("https://user:password@example.test/", "Development", "http://localhost:5168", null)]
    [InlineData("https://example.test/?token=SENSITIVE", "Development", "http://localhost:5168", null)]
    [InlineData("https://example.test/#SENSITIVE", "Development", "http://localhost:5168", null)]
    [InlineData("not-a-url", "Development", "http://localhost:5168", null)]
    [InlineData("", "Development", "http://localhost:5168", null)]
    [InlineData("  ", "Development", "http://localhost:5168", null)]
    [InlineData("http://127.1:5168", "Development", "http://localhost:5168", null)]
    [InlineData("http://2130706433:5168", "Development", "http://localhost:5168", null)]
    public void SharedRulesAndSanitizedWarning(string? configured, string environment, string fallback, string? expected)
    {
        var log = new RecordingLogger<PublicBaseUrlProvider>();
        var provider = Create(configured, environment, log);
        Assert.Equal(expected, provider.Resolve(fallback));
        if (expected is null)
        {
            Assert.Equal("Email link skipped: App:BaseUrl is missing or invalid", Assert.Single(log.Messages));
            Assert.All(log.Exceptions, error => Assert.Null(error));
        }
        else Assert.Empty(log.Messages);
    }

    internal static PublicBaseUrlProvider Create(string? url, string environment = "Production",
        RecordingLogger<PublicBaseUrlProvider>? log = null) =>
        new(new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["App:BaseUrl"] = url }).Build(),
            new UrlEnvironment { EnvironmentName = environment },
            log ?? new RecordingLogger<PublicBaseUrlProvider>());
}

internal sealed class UrlEnvironment : IHostEnvironment
{
    public string EnvironmentName { get; set; } = "Production";
    public string ApplicationName { get; set; } = "Test";
    public string ContentRootPath { get; set; } = "";
    public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
}
