using System.Net;
using System.Text.RegularExpressions;
using hotjob.Controllers;
using hotjob.DTOs.Authentication;
using hotjob.Services.Account.EmailVerification;
using hotjob.Services.Account.PasswordRecovery;
using hotjob.Services.Email;
using hotjob.Tests.PasswordRecoveryTests;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace hotjob.Tests.EmailVerificationTests;

public sealed class SharedBaseUrlFlowTests
{
    [Theory]
    [InlineData("https://sample.ngrok-free.app/", "Production", "http://localhost:5168", "https://sample.ngrok-free.app")]
    [InlineData("http://localhost:5168", "Development", "https://sample.ngrok-free.app", "http://localhost:5168")]
    [InlineData("http://127.0.0.1:5168/", "Development", "https://sample.ngrok-free.app", "http://127.0.0.1:5168")]
    [InlineData("https://sample.ngrok-free.app/app/", "Development", "http://localhost:5168", "https://sample.ngrok-free.app/app")]
    [InlineData("http://localhost:5168", "Production", "https://sample.ngrok-free.app", null)]
    [InlineData("http://example.com", "Production", "http://localhost:5168", null)]
    [InlineData("http://example.com", "Development", "http://localhost:5168", null)]
    [InlineData("http://example.com", "Staging", "http://localhost:5168", null)]
    [InlineData(null, "Development", "http://localhost:5168", "http://localhost:5168")]
    [InlineData(null, "Development", "http://127.0.0.1:5168", "http://127.0.0.1:5168")]
    [InlineData(null, "Development", "https://sample.ngrok-free.app", null)]
    [InlineData(null, "Production", "http://localhost:5168", null)]
    [InlineData(null, "Staging", "http://localhost:5168", null)]
    [InlineData("https://user:SENSITIVE@example.test/?token=SENSITIVE", "Development", "http://localhost:5168", null)]
    public async Task ResetRegistrationAndResendSharePolicy(
        string? configured, string environment, string requestOrigin, string? expected)
    {
        var sender = new FakeEmailSender();
        var log = new RecordingLogger<PublicBaseUrlProvider>();
        await using var fx = await RecoveryFixture.CreateAsync(sender, services =>
        {
            services.AddSingleton<IHostEnvironment>(new UrlEnvironment { EnvironmentName = environment });
            services.AddSingleton<ILogger<PublicBaseUrlProvider>>(log);
        }, new() { ["App:BaseUrl"] = configured });
        var user = await fx.SeedUserAsync("sensitive-address@example.test");
        var uri = new Uri(requestOrigin);
        var http = new DefaultHttpContext();
        http.Request.Scheme = uri.Scheme;
        http.Request.Host = new HostString(uri.Host, uri.Port);
        http.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.1");
        var controller = new AccountController(fx.Service)
        {
            ControllerContext = new ControllerContext { HttpContext = http }
        };
        var resetResult = Assert.IsType<OkObjectResult>(await controller.ForgotPassword(
            new ForgotPasswordRequest { Email = user.Email! },
            fx.GetService<IPasswordResetService>(), CancellationToken.None));
        Assert.Equal(PasswordResetService.RequestNotice, resetResult.Value);
        var resetQueue = fx.GetService<PasswordResetQueue>();
        resetQueue.Complete();
        await foreach (var job in resetQueue.ReadAllAsync(CancellationToken.None))
            await fx.GetService<PasswordResetDelivery>().DeliverAsync(job, CancellationToken.None);

        user.EmailConfirmed = false;
        Assert.True((await fx.UserManager.UpdateAsync(user)).Succeeded);
        var caller = new PasswordResetCallerContext(new HttpContextAccessor { HttpContext = http });
        var delivery = new RegistrationVerificationDelivery(fx.UserManager, sender,
            fx.GetService<PublicBaseUrlProvider>(), Options.Create(new PasswordResetOptions()),
            NullLogger<RegistrationVerificationDelivery>.Instance, caller);
        Assert.Equal(expected is not null, await delivery.SendAsync(user.Id));

        var queue = new VerificationResendQueue();
        var resend = new VerificationResendService(queue, new PasswordResetRateLimiter(TimeProvider.System),
            fx.GetService<PublicBaseUrlProvider>());
        Assert.Equal(VerificationResendService.Notice,
            Assert.IsType<OkObjectResult>(controller.ResendVerification(
                new VerificationResendRequest { Email = user.Email }, resend)).Value);
        Assert.Equal(expected is not null, queue.TryRead(out var resendJob));
        if (resendJob is not null)
        {
            // Background delivery no longer has an HTTP request/circuit.
            var background = new RegistrationVerificationDelivery(fx.UserManager, sender,
                fx.GetService<PublicBaseUrlProvider>(), Options.Create(new PasswordResetOptions()),
                NullLogger<RegistrationVerificationDelivery>.Instance);
            Assert.True(await background.SendAsync(user.Id, CancellationToken.None, resendJob.BaseUrl));
        }

        if (expected is not null)
        {
            Assert.Equal(3, sender.Messages.Count);
            var urls = sender.Messages.Select(mail => WebUtility.HtmlDecode(
                Regex.Match(mail.Body, "href=\"([^\"]+)\"").Groups[1].Value)).ToArray();
            Assert.StartsWith(expected + "/reset-password?", urls[0]);
            Assert.StartsWith(expected + "/confirm-email?", urls[1]);
            Assert.StartsWith(expected + "/confirm-email?", urls[2]);
            Assert.All(urls, url => Assert.Equal(new Uri(expected).Authority, new Uri(url).Authority));
            Assert.Empty(log.Messages);
        }
        else
        {
            Assert.Empty(sender.Messages);
            Assert.Equal(3, log.Messages.Count);
            Assert.All(log.Messages, text => Assert.Equal(
                "Email link skipped: App:BaseUrl is missing or invalid", text));
            Assert.All(log.Levels, level => Assert.Equal(LogLevel.Warning, level));
            Assert.All(log.Exceptions, exception => Assert.Null(exception));
        }
    }
}
