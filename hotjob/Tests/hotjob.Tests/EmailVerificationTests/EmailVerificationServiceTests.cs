using System.Text;
using hotjob.Services.Account.EmailVerification;
using hotjob.Tests.Support;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;

namespace hotjob.Tests.EmailVerificationTests;

public sealed class EmailVerificationServiceTests
{
    [Fact]
    public async Task ValidTokenConfirmsOnce()
    {
        await using var fx = await TestFixture.CreateAsync();
        var user = await fx.SeedUserAsync();
        user.EmailConfirmed = false;
        Assert.True((await fx.UserManager.UpdateAsync(user)).Succeeded);
        var token = Encode(await fx.UserManager.GenerateEmailConfirmationTokenAsync(user));
        var service = new EmailVerificationService(fx.UserManager, fx.Db);

        Assert.True((await service.ConfirmRegistrationAsync(user.Id, token)).Success);
        Assert.True((await fx.UserManager.FindByIdAsync(user.Id))!.EmailConfirmed);
        Assert.False((await service.ConfirmRegistrationAsync(user.Id, token)).Success);
    }

    [Fact]
    public async Task InvalidAndAlteredTokensDoNotConfirm()
    {
        await using var fx = await TestFixture.CreateAsync();
        var user = await fx.SeedUserAsync();
        user.EmailConfirmed = false;
        Assert.True((await fx.UserManager.UpdateAsync(user)).Succeeded);
        var service = new EmailVerificationService(fx.UserManager, fx.Db);
        var token = Encode(await fx.UserManager.GenerateEmailConfirmationTokenAsync(user));

        Assert.False((await service.ConfirmRegistrationAsync(user.Id, "%%%")).Success);
        Assert.False((await service.ConfirmRegistrationAsync(user.Id, Encode("altered" + token))).Success);
        Assert.False((await fx.UserManager.FindByIdAsync(user.Id))!.EmailConfirmed);
    }

    [Fact]
    public async Task ExpiredTokenDoesNotConfirm()
    {
        await using var fx = await TestFixture.CreateAsync(services =>
            services.Configure<DataProtectionTokenProviderOptions>(o => o.TokenLifespan = TimeSpan.FromSeconds(-1)));
        var user = await fx.SeedUserAsync();
        user.EmailConfirmed = false;
        Assert.True((await fx.UserManager.UpdateAsync(user)).Succeeded);
        var token = Encode(await fx.UserManager.GenerateEmailConfirmationTokenAsync(user));

        Assert.False((await new EmailVerificationService(fx.UserManager, fx.Db)
            .ConfirmRegistrationAsync(user.Id, token)).Success);
        Assert.False((await fx.UserManager.FindByIdAsync(user.Id))!.EmailConfirmed);
    }

    [Fact]
    public void LinkEncodesValuesAndPreservesPathBase()
    {
        var url = EmailVerificationLink.Build("https://example.test/app/", "id+&", "token/+=",
            "a+b@example.test");
        var uri = new Uri(url);
        Assert.Empty(uri.Query);
        var query = QueryHelpers.ParseQuery(uri.Fragment.TrimStart('#'));
        Assert.Equal("/app/confirm-email", uri.AbsolutePath);
        Assert.Equal("id+&", query["userId"].ToString());
        Assert.Equal("token/+=", query["token"].ToString());
        Assert.Equal("a+b@example.test", query["newEmail"].ToString());
    }

    [Theory]
    [InlineData("http://example.test/")]
    [InlineData("https://example.test/?next=x")]
    [InlineData("https://user@example.test/")]
    [InlineData("javascript:alert(1)")]
    public void ProductionRejectsUnsafeOrigins(string origin) =>
        Assert.Null(PublicBaseUrlTests.Create(origin).Resolve("https://attacker.test/"));

    [Fact]
    public void ProductionNeverFallsBackToRequestOrigin() =>
        Assert.Null(PublicBaseUrlTests.Create(null).Resolve("https://attacker.test/"));

    private static string Encode(string token) => WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(token));
}
