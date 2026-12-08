using System.Reflection;
using hotjob.Components;
using hotjob.Components.Pages;
using hotjob.DTOs.Authentication;
using hotjob.Tests.Support;

namespace hotjob.Tests;

public sealed class LoginVerificationUiTests
{
    [Fact]
    public async Task NormalLoginHasNoVerificationUi_ExplicitStateCanBeDismissed()
    {
        await using var ui = await AuthUiTestContext.CreateAsync();
        await ui.RenderAsync(typeof(LoginPage));
        var page = ui.Single<LoginPage>();
        var form = ui.GetField<LoginRequest>(page, "form")!;
        form.Email = "first@example.test";
        var html = await ui.HtmlAsync();
        Assert.DoesNotContain("Didn't receive a verification email?", html);
        Assert.DoesNotContain("id=\"verification-email\"", html);

        await ui.InvokeAsync(page, "OpenVerification");
        html = await ui.HtmlAsync();
        Assert.Contains("id=\"verification-email\"", html);
        Assert.Contains("first@example.test", html);
        Assert.Contains("Didn't receive the email?", html);
        Assert.Contains("Check your spam folder or request a new verification link.", html);

        ui.SetField(page, "verificationEmail", "manual@example.test");
        form.Email = "second@example.test";
        await ui.InvokeAsync(page, "DismissVerification");
        Assert.DoesNotContain("id=\"verification-email\"", await ui.HtmlAsync());
        await ui.InvokeAsync(page, "OpenVerification");
        Assert.Contains("manual@example.test", await ui.HtmlAsync());
    }

    [Theory]
    [InlineData("1")]
    [InlineData("0")]
    public async Task RegistrationNoticeExpandsResendAndKeepsConfiguredExpiry(string flag)
    {
        await using var ui = await AuthUiTestContext.CreateAsync();
        await ui.RenderAsync(typeof(LoginPage));
        var page = ui.Single<LoginPage>();
        typeof(LoginPage).GetProperty("CheckEmail", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(page, flag);
        await ui.InvokeAsync(page, "OnParametersSet");
        var html = await ui.HtmlAsync();
        Assert.Contains("id=\"verification-email\"", html);
        Assert.Contains(flag == "1" ? "verification-alert--success" : "verification-alert--warning", html);
        if (flag == "1") Assert.Contains("1 hour", html);
        await ui.InvokeAsync(page, "DismissVerification");
        html = await ui.HtmlAsync();
        Assert.DoesNotContain("id=\"verification-email\"", html);
        Assert.DoesNotContain("verification-alert", html);
    }

    [Fact]
    public async Task UnverifiedLoginExpandsResendAndGenericRequestNoticeIsRetained()
    {
        await using var ui = await AuthUiTestContext.CreateAsync(new AuthUiOptions
        {
            JavaScript = new AuthJavaScript { Handler = (_, _) => Task.FromResult(new AuthApiResult
            {
                Ok = false, Status = 401,
                Errors = ["Please verify your email before signing in. You can request another verification email."]
            }) }
        });
        await ui.RenderAsync(typeof(LoginPage));
        var page = ui.Single<LoginPage>();
        ui.GetField<LoginRequest>(page, "form")!.Email = "person@example.test";
        await ui.InvokeAsync(page, "SubmitAsync");
        Assert.Contains("id=\"verification-email\"", await ui.HtmlAsync());
        Assert.Contains("person@example.test", await ui.HtmlAsync());
        await ui.InvokeAsync(page, "ResendVerification");
        var html = await ui.HtmlAsync();
        Assert.Contains("If an unconfirmed account matches that email", html);
        Assert.Contains("Links expire in 1 hour", html);
        // Resend reports a queued request, not a delivered email: neutral feedback.
        Assert.Contains("verification-alert--info", html);
        await ui.InvokeAsync(page, "DismissVerification");
        html = await ui.HtmlAsync();
        Assert.DoesNotContain("id=\"verification-email\"", html);
        Assert.DoesNotContain("Please verify your email", html);
    }

    [Fact]
    public async Task ResendFlagOpensVerificationButNormalCredentialFailureDoesNot()
    {
        await using var ui = await AuthUiTestContext.CreateAsync(new AuthUiOptions
        {
            JavaScript = new AuthJavaScript { Handler = (_, _) => Task.FromResult(new AuthApiResult
            {
                Ok = false, Status = 401, Errors = ["Invalid email or password."]
            }) }
        });
        await ui.RenderAsync(typeof(LoginPage));
        var page = ui.Single<LoginPage>();
        await ui.InvokeAsync(page, "SubmitAsync");
        Assert.DoesNotContain("id=\"verification-email\"", await ui.HtmlAsync());
        typeof(LoginPage).GetProperty("Resend", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(page, "1");
        await ui.InvokeAsync(page, "OnParametersSet");
        Assert.Contains("id=\"verification-email\"", await ui.HtmlAsync());
        Assert.Contains("Back to sign in", await ui.HtmlAsync());
    }
}
