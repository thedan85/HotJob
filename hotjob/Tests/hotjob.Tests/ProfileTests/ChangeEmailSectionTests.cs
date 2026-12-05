using hotjob.Components.Account;
using hotjob.Services.Account.EmailChange;
using hotjob.Services.Authentication;
using hotjob.Services.Common;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;

namespace hotjob.Tests;

public sealed class ChangeEmailSectionTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DefaultStateShowsVerificationAndOnlyOffersEligibleAccountsAButton(bool eligible)
    {
        var collection = new ServiceCollection();
        collection.AddLogging();
        collection.AddSingleton<IEmailChangeService>(new StatusService(eligible));
        collection.AddSingleton<AuthSession>();
        collection.AddSingleton<hotjob.Services.Authentication.ITokenService>(new hotjob.Services.Authentication.TokenService(Microsoft.Extensions.Options.Options.Create(new hotjob.Services.Authentication.JwtOptions { SecretKey = "test-secret-key-at-least-32-chars-long", Issuer = "HotJobTest", Audience = "HotJobTestClient", AccessTokenMinutes = 60 })));
        collection.AddSingleton<HotJobAuthStateProvider>();
        collection.AddSingleton<NavigationManager>(new TestNavigation());
        collection.AddSingleton<IJSRuntime>(new NoJs());
        await using var services = collection.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        var html = await renderer.Dispatcher.InvokeAsync(async () =>
            (await renderer.RenderComponentAsync<ChangeEmailSection>(ParameterView.FromDictionary(
                new Dictionary<string, object?> { ["CurrentEmail"] = "old@example.test", ["EmailConfirmed"] = true }))).ToHtmlString());
        Assert.Contains("old@example.test", html);
        Assert.Contains("Verified", html);
        Assert.Equal(eligible, html.Contains("Change email address"));
        if (!eligible) Assert.Contains("Google-linked accounts", html);
    }

    private sealed class StatusService(bool eligible) : IEmailChangeService
    {
        public Task<ServiceResult<EmailChangeStatus>> GetStatusAsync(CancellationToken ct = default) =>
            Task.FromResult(ServiceResult<EmailChangeStatus>.Ok(new(eligible, null)));
        public Task<ServiceResult<string>> BeginAsync(string password, string email, string confirmation, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<ServiceResult> ConfirmAsync(string id, string code, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<ServiceResult> CancelAsync(CancellationToken ct = default) => throw new NotImplementedException();
    }
    private sealed class TestNavigation : NavigationManager
    {
        public TestNavigation() => Initialize("https://example.test/", "https://example.test/profile");
    }
    private sealed class NoJs : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => throw new NotImplementedException();
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) => throw new NotImplementedException();
    }
}
