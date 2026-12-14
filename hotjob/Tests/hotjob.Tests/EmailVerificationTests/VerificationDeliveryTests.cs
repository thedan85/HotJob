using hotjob.Services.Account.EmailVerification;
using hotjob.Services.Account;
using hotjob.DTOs.Authentication;
using hotjob.Services.Account.PasswordRecovery;
using hotjob.Services.Common;
using hotjob.Tests.PasswordRecoveryTests;
using hotjob.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.AspNetCore.WebUtilities;

namespace hotjob.Tests.EmailVerificationTests;

public sealed class VerificationDeliveryTests
{
    [Theory]
    [InlineData(AccountType.Candidate)]
    [InlineData(AccountType.Employer)]
    public async Task RegistrationCreatesUnconfirmedAccountAndSendsEmail(AccountType accountType)
    {
        await using var fx = await TestFixture.CreateAsync();
        var sender = new FakeEmailSender();
        var config = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["App:BaseUrl"] = "https://example.test/" }).Build();
        var delivery = new RegistrationVerificationDelivery(fx.UserManager, sender, PublicBaseUrlTests.Create(config["App:BaseUrl"]),
            Options.Create(new PasswordResetOptions()), NullLogger<RegistrationVerificationDelivery>.Instance);
        var service = new AccountService(fx.UserManager, fx.RoleManager, fx.Db, fx.AuthService,
            NullLogger<AccountService>.Instance, delivery);
        var result = await service.RegisterAsync(new RegisterAccountRequest
        {
            Email = "new@example.test", Password = "Str0ng!Pass1", FullName = "New User",
            AccountType = accountType, CompanyName = accountType == AccountType.Employer ? "Example Company" : null,
            Position = accountType == AccountType.Employer ? "Manager" : null
        });
        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.False((await fx.UserManager.FindByIdAsync(result.Data!.UserId))!.EmailConfirmed);
        Assert.True(result.Data.VerificationEmailSent);
        Assert.Single(sender.Messages);
    }

    [Fact]
    public async Task DuplicateRegistrationReturnsValidationErrorAndSendsNoEmail()
    {
        await using var fx = await TestFixture.CreateAsync();
        var sender = new FakeEmailSender();
        var config = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["App:BaseUrl"] = "https://example.test/" }).Build();
        var delivery = new RegistrationVerificationDelivery(fx.UserManager, sender, PublicBaseUrlTests.Create(config["App:BaseUrl"]),
            Options.Create(new PasswordResetOptions()), NullLogger<RegistrationVerificationDelivery>.Instance);
        var service = new AccountService(fx.UserManager, fx.RoleManager, fx.Db, fx.AuthService,
            NullLogger<AccountService>.Instance, delivery);

        var first = await service.RegisterAsync(new RegisterAccountRequest
        {
            Email = "dup-mail@example.test", Password = "Str0ng!Pass1", FullName = "First Person",
            AccountType = AccountType.Candidate
        });
        Assert.True(first.Success, string.Join("; ", first.Errors));
        Assert.Single(sender.Messages);
        sender.Messages.Clear();

        var duplicate = await service.RegisterAsync(new RegisterAccountRequest
        {
            Email = "dup-mail@example.test", Password = "Str0ng!Pass1", FullName = "Second Person",
            AccountType = AccountType.Candidate
        });

        Assert.False(duplicate.Success);
        Assert.Equal(ServiceErrorType.Validation, duplicate.ErrorType);
        Assert.Equal(["This email is already in use."], duplicate.Errors);
        Assert.Null(duplicate.Data);
        Assert.Empty(sender.Messages);
        Assert.Equal(1, await fx.Db.Users.CountAsync());
        Assert.Equal("First Person", (await fx.Db.Candidates.SingleAsync()).FullName);
    }

    [Fact]
    public async Task RegistrationSurvivesDeliveryFailureAndReportsNoEmailSent()
    {
        await using var fx = await TestFixture.CreateAsync();
        var sender = new FakeEmailSender { Failure = new InvalidOperationException("smtp failure") };
        var config = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["App:BaseUrl"] = "https://example.test/" }).Build();
        var delivery = new RegistrationVerificationDelivery(fx.UserManager, sender, PublicBaseUrlTests.Create(config["App:BaseUrl"]),
            Options.Create(new PasswordResetOptions()), NullLogger<RegistrationVerificationDelivery>.Instance);
        var service = new AccountService(fx.UserManager, fx.RoleManager, fx.Db, fx.AuthService,
            NullLogger<AccountService>.Instance, delivery);
        var result = await service.RegisterAsync(new RegisterAccountRequest
        {
            Email = "new@example.test", Password = "Str0ng!Pass1", FullName = "New User",
            AccountType = AccountType.Candidate
        });
        Assert.True(result.Success);
        Assert.False(result.Data!.VerificationEmailSent);
        Assert.False((await fx.UserManager.FindByIdAsync(result.Data.UserId))!.EmailConfirmed);
    }

    [Fact]
    public async Task RegistrationEmailLinkConfirmsBeforePasswordLogin()
    {
        await using var fx = await TestFixture.CreateAsync();
        var sender = new FakeEmailSender();
        var config = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["App:BaseUrl"] = "https://example.test/" }).Build();
        var delivery = new RegistrationVerificationDelivery(fx.UserManager, sender, PublicBaseUrlTests.Create(config["App:BaseUrl"]),
            Options.Create(new PasswordResetOptions()), NullLogger<RegistrationVerificationDelivery>.Instance);
        var service = new AccountService(fx.UserManager, fx.RoleManager, fx.Db, fx.AuthService,
            NullLogger<AccountService>.Instance, delivery);
        var registered = await service.RegisterAsync(new RegisterAccountRequest
        {
            Email = "person@example.test", Password = "Str0ng!Pass1", FullName = "Person",
            AccountType = AccountType.Candidate
        });
        Assert.True(registered.Success);
        var login = new LoginRequest { Email = "person@example.test", Password = "Str0ng!Pass1" };
        Assert.False((await fx.AuthService.LoginAsync(login)).Success);
        var html = Assert.Single(sender.Messages).Body;
        var href = System.Text.RegularExpressions.Regex.Match(html, "href=\"([^\"]+)\"").Groups[1].Value;
        var uri = new Uri(System.Net.WebUtility.HtmlDecode(href));
        Assert.Empty(uri.Query);
        var query = QueryHelpers.ParseQuery(uri.Fragment.TrimStart('#'));
        var verification = new EmailVerificationService(fx.UserManager, fx.Db);
        Assert.True((await verification.ConfirmRegistrationAsync(query["userId"]!, query["token"]!)).Success);
        Assert.True((await fx.AuthService.LoginAsync(login)).Success);
    }

    [Fact]
    public async Task DeliveryUsesTrustedBaseAndConfiguredLifetime()
    {
        await using var fx = await TestFixture.CreateAsync();
        var user = await fx.SeedUserAsync("candidate@example.test");
        user.EmailConfirmed = false;
        Assert.True((await fx.UserManager.UpdateAsync(user)).Succeeded);
        var sender = new FakeEmailSender();
        var config = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["App:BaseUrl"] = "https://example.test/app/" }).Build();
        var delivery = new RegistrationVerificationDelivery(fx.UserManager, sender, PublicBaseUrlTests.Create(config["App:BaseUrl"]),
            Options.Create(new PasswordResetOptions { TokenLifetime = TimeSpan.FromMinutes(30) }),
            NullLogger<RegistrationVerificationDelivery>.Instance);

        Assert.True(await delivery.SendAsync(user.Id));
        var mail = Assert.Single(sender.Messages);
        Assert.Equal(user.Email, mail.To);
        Assert.Contains("https://example.test/app/confirm-email#", mail.Body);
        Assert.Contains("30 minutes", mail.Body);
        Assert.DoesNotContain("attacker.test", mail.Body);
    }

    [Fact]
    public async Task Resend_InvalidatesPreviousVerificationToken()
    {
        await using var fx = await TestFixture.CreateAsync();
        var user = await fx.SeedUserAsync("candidate@example.test");
        user.EmailConfirmed = false;
        Assert.True((await fx.UserManager.UpdateAsync(user)).Succeeded);
        var sender = new FakeEmailSender();
        var config = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["App:BaseUrl"] = "https://example.test/" }).Build();
        var delivery = new RegistrationVerificationDelivery(fx.UserManager, sender, PublicBaseUrlTests.Create(config["App:BaseUrl"]),
            Options.Create(new PasswordResetOptions()), NullLogger<RegistrationVerificationDelivery>.Instance);

        Assert.True(await delivery.SendAsync(user.Id));
        Assert.True(await delivery.SendAsync(user.Id));

        var tokens = sender.Messages.Select(mail =>
        {
            var href = System.Text.RegularExpressions.Regex.Match(mail.Body, "href=\"([^\"]+)\"").Groups[1].Value;
            var uri = new Uri(System.Net.WebUtility.HtmlDecode(href));
            Assert.Empty(uri.Query);
            return QueryHelpers.ParseQuery(uri.Fragment.TrimStart('#'))["token"]!.ToString();
        }).ToArray();
        var verification = new EmailVerificationService(fx.UserManager, fx.Db);

        Assert.False((await verification.ConfirmRegistrationAsync(user.Id, tokens[0])).Success);
        Assert.True((await verification.ConfirmRegistrationAsync(user.Id, tokens[1])).Success);
    }

    [Fact]
    public async Task DeliveryFailureDoesNotConfirmOrDeleteAccount()
    {
        await using var fx = await TestFixture.CreateAsync();
        var user = await fx.SeedUserAsync("candidate@example.test");
        user.EmailConfirmed = false;
        Assert.True((await fx.UserManager.UpdateAsync(user)).Succeeded);
        var sender = new FakeEmailSender { Failure = new InvalidOperationException("smtp failure") };
        var config = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["App:BaseUrl"] = "https://example.test/" }).Build();
        var delivery = new RegistrationVerificationDelivery(fx.UserManager, sender, PublicBaseUrlTests.Create(config["App:BaseUrl"]),
            Options.Create(new PasswordResetOptions()), NullLogger<RegistrationVerificationDelivery>.Instance);

        Assert.False(await delivery.SendAsync(user.Id));
        Assert.False((await fx.UserManager.FindByIdAsync(user.Id))!.EmailConfirmed);
    }
}
