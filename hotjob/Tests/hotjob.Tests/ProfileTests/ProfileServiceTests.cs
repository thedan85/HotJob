using hotjob.Data;
using hotjob.DTOs.Authentication;
using hotjob.Models.Users;
using hotjob.Services.Common;
using hotjob.Tests.Support;
using Microsoft.EntityFrameworkCore;

namespace hotjob.Tests;

public sealed class ProfileServiceTests
{
    [Fact]
    public async Task GetProfile_Candidate_ReturnsUnion()
    {
        await using var fx = await TestFixture.CreateAsync();
        var register = await fx.Service.RegisterAsync(new RegisterAccountRequest
        {
            Email = "candidate@example.com",
            Password = "Str0ng!Pass1",
            FullName = "Candidate",
            AccountType = AccountType.Candidate
        });

        var result = await fx.Service.GetProfileAsync(register.Data!.UserId);

        Assert.True(result.Success);
        Assert.Equal("candidate@example.com", result.Data!.Email);
        Assert.True(result.Data.HasCandidateProfile);
        Assert.False(result.Data.HasEmployerProfile);
        Assert.Equal("Candidate", result.Data.Candidate!.FullName);
    }

    [Fact]
    public async Task Update_Candidate_AllFields_Trims()
    {
        await using var fx = await TestFixture.CreateAsync();
        var register = await RegisterCandidateAsync(fx);

        var result = await fx.Service.UpdateProfileAsync(register.Data!.UserId, new UpdateProfileRequest
        {
            FullName = "  Updated Name  ",
            DateOfBirth = new DateOnly(1990, 1, 2),
            Gender = Gender.Other,
            Address = "  Address  ",
            GithubUrl = "https://github.com/example"
        });

        Assert.True(result.Success);
        Assert.Equal("Updated Name", result.Data!.Candidate!.FullName);
        Assert.Equal("Address", result.Data.Candidate.Address);
        Assert.Equal("https://github.com/example", result.Data.Candidate.GithubUrl);
    }

    [Fact]
    public async Task GetProfile_Candidate_ReturnsDiscoverability()
    {
        await using var fx = await TestFixture.CreateAsync();
        var register = await RegisterCandidateAsync(fx);
        var candidate = await fx.Db.Candidates.SingleAsync(row => row.UserId == register.Data!.UserId);
        candidate.IsDiscoverable = true;
        await fx.Db.SaveChangesAsync();

        var result = await fx.Service.GetProfileAsync(register.Data!.UserId);

        Assert.True(result.Success);
        Assert.True(result.Data!.Candidate!.IsDiscoverable);
    }

    [Fact]
    public async Task Update_Email_Duplicate_IsRejectedAsUnavailable()
    {
        await using var fx = await TestFixture.CreateAsync();
        var first = await RegisterCandidateAsync(fx, "first@example.com");
        await RegisterCandidateAsync(fx, "second@example.com");

        var result = await fx.Service.UpdateProfileAsync(first.Data!.UserId, new UpdateProfileRequest
        {
            Email = "second@example.com"
        });

        Assert.False(result.Success);
        Assert.Equal(ServiceErrorType.Validation, result.ErrorType);
        Assert.Contains("Changing email is not available yet", result.Errors);
    }

    [Fact]
    public async Task Update_Employer_Position_Empty_Clears()
    {
        await using var fx = await TestFixture.CreateAsync();
        var user = await fx.SeedUserAsync("employer@example.com", role: AppRoles.Employer);
        var company = new CompanyProfile { CompanyName = "Company" };
        fx.Db.CompanyProfiles.Add(company);
        await fx.Db.SaveChangesAsync();
        fx.Db.Employers.Add(new Employer
        {
            UserId = user.Id,
            CompanyProfileId = company.Id,
            FullName = "Employer",
            Position = "Manager"
        });
        await fx.Db.SaveChangesAsync();

        var result = await fx.Service.UpdateProfileAsync(user.Id, new UpdateProfileRequest { Position = "" });

        Assert.True(result.Success);
        Assert.Null(result.Data!.Employer!.Position);
    }

    [Fact]
    public async Task ChangePassword_WrongCurrent_ReturnsUnauthorized()
    {
        await using var fx = await TestFixture.CreateAsync();
        var user = await fx.SeedUserAsync();

        var result = await fx.Service.ChangePasswordAsync(user.Id, new ChangePasswordRequest
        {
            CurrentPassword = "Wrong123!",
            NewPassword = "New123!Pass1"
        });

        Assert.False(result.Success);
        Assert.Equal(ServiceErrorType.Unauthorized, result.ErrorType);
    }

    [Fact]
    public async Task ChangePassword_WrongCurrentRepeatedly_LocksAccount()
    {
        await using var fx = await TestFixture.CreateAsync();
        var user = await fx.SeedUserAsync();
        var maxAttempts = fx.UserManager.Options.Lockout.MaxFailedAccessAttempts;

        for (var i = 0; i < maxAttempts; i++)
        {
            var attempt = await fx.Service.ChangePasswordAsync(user.Id, new ChangePasswordRequest
            {
                CurrentPassword = "Wr0ng!Pass99",
                NewPassword = "New123!Pass1"
            });
            Assert.False(attempt.Success);
            Assert.Equal(ServiceErrorType.Unauthorized, attempt.ErrorType);
        }

        fx.Db.ChangeTracker.Clear();
        var reloaded = await fx.UserManager.FindByIdAsync(user.Id);
        Assert.NotNull(reloaded);
        Assert.True(await fx.UserManager.IsLockedOutAsync(reloaded!));

        // Even the correct current password is now rejected.
        var locked = await fx.Service.ChangePasswordAsync(user.Id, new ChangePasswordRequest
        {
            CurrentPassword = "Str0ng!Pass1",
            NewPassword = "New123!Pass1"
        });
        Assert.False(locked.Success);
        Assert.Equal(ServiceErrorType.Unauthorized, locked.ErrorType);
    }

    [Fact]
    public async Task ChangePassword_SameAsCurrent_Rejected()
    {
        await using var fx = await TestFixture.CreateAsync();
        var user = await fx.SeedUserAsync();

        var result = await fx.Service.ChangePasswordAsync(user.Id, new ChangePasswordRequest
        {
            CurrentPassword = "Str0ng!Pass1",
            NewPassword = "Str0ng!Pass1"
        });

        Assert.False(result.Success);
        Assert.Equal(ServiceErrorType.Validation, result.ErrorType);
        Assert.Contains("differ from your current password", result.Errors.Single(), StringComparison.OrdinalIgnoreCase);
        Assert.True(await fx.UserManager.CheckPasswordAsync(user, "Str0ng!Pass1"));
    }

    [Fact]
    public async Task ChangePassword_Ok_RevokesSessions()
    {
        await using var fx = await TestFixture.CreateAsync();
        var user = await fx.SeedUserAsync();
        var login = await fx.AuthService.LoginAsync(new LoginRequest
        {
            Email = "user@example.com",
            Password = "Str0ng!Pass1"
        });

        var result = await fx.Service.ChangePasswordAsync(user.Id, new ChangePasswordRequest
        {
            CurrentPassword = "Str0ng!Pass1",
            NewPassword = "New123!Pass1"
        });

        Assert.True(result.Success);
        Assert.True(await fx.Db.RefreshTokens.AllAsync(token => token.RevokedAtUtc != null));
        Assert.NotNull(login.Data);
    }

    [Fact]
    public async Task ChangePassword_WeakNewPassword_ReturnsPolicyErrorsAndKeepsSession()
    {
        await using var fx = await TestFixture.CreateAsync();
        var user = await fx.SeedUserAsync();
        var login = await fx.AuthService.LoginAsync(new LoginRequest
        {
            Email = "user@example.com",
            Password = "Str0ng!Pass1"
        });
        Assert.True(login.Success);

        var result = await fx.Service.ChangePasswordAsync(user.Id, new ChangePasswordRequest
        {
            CurrentPassword = "Str0ng!Pass1",
            NewPassword = "weak"
        });

        Assert.False(result.Success);
        Assert.Equal(ServiceErrorType.Validation, result.ErrorType);
        Assert.Contains(
            "Password must contain an uppercase letter, lowercase letter, number, and special character.",
            result.Errors);
        Assert.True(await fx.UserManager.CheckPasswordAsync(user, "Str0ng!Pass1"));
        Assert.True((await fx.AuthService.GetSessionAsync(login.Data!.RefreshToken)).Success);
    }

    [Fact]
    public async Task ChangePassword_Ok_OldRefreshTokensCannotRefreshOrRestoreSession()
    {
        await using var fx = await TestFixture.CreateAsync();
        var user = await fx.SeedUserAsync();
        var first = await fx.AuthService.LoginAsync(new LoginRequest
        {
            Email = "user@example.com",
            Password = "Str0ng!Pass1"
        });
        var second = await fx.AuthService.LoginAsync(new LoginRequest
        {
            Email = "user@example.com",
            Password = "Str0ng!Pass1"
        });
        Assert.True(first.Success);
        Assert.True(second.Success);

        var result = await fx.Service.ChangePasswordAsync(user.Id, new ChangePasswordRequest
        {
            CurrentPassword = "Str0ng!Pass1",
            NewPassword = "New123!Pass1"
        });

        Assert.True(result.Success);
        foreach (var token in new[] { first.Data!.RefreshToken, second.Data!.RefreshToken })
        {
            var restored = await fx.AuthService.GetSessionAsync(token);
            Assert.False(restored.Success);
            Assert.Equal(ServiceErrorType.Unauthorized, restored.ErrorType);

            var refreshed = await fx.AuthService.RefreshAsync(token);
            Assert.False(refreshed.Success);
            Assert.Equal(ServiceErrorType.Unauthorized, refreshed.ErrorType);
        }

        var oldPasswordLogin = await fx.AuthService.LoginAsync(new LoginRequest
        {
            Email = "user@example.com",
            Password = "Str0ng!Pass1"
        });
        var newPasswordLogin = await fx.AuthService.LoginAsync(new LoginRequest
        {
            Email = "user@example.com",
            Password = "New123!Pass1"
        });
        Assert.False(oldPasswordLogin.Success);
        Assert.True(newPasswordLogin.Success);
    }

    [Fact]
    public async Task Update_Candidate_PositionSummaryPrefs_RoundTrips()
    {
        await using var fx = await TestFixture.CreateAsync();
        var register = await RegisterCandidateAsync(fx);

        var result = await fx.Service.UpdateProfileAsync(register.Data!.UserId, new UpdateProfileRequest
        {
            Position = "Senior Marketing Specialist",
            Summary = "Growth lead with SEO focus.",
            JobSeekingStatus = "Actively looking",
            PreferredWorkModel = "Hybrid / Remote",
            PreferredLocation = "Ho Chi Minh City"
        });

        Assert.True(result.Success);
        Assert.Equal("Senior Marketing Specialist", result.Data!.Candidate!.Position);
        Assert.Equal("Growth lead with SEO focus.", result.Data.Candidate.Summary);
        Assert.Equal("Actively looking", result.Data.Candidate.JobSeekingStatus);
        Assert.Equal("Hybrid / Remote", result.Data.Candidate.PreferredWorkModel);
        Assert.Equal("Ho Chi Minh City", result.Data.Candidate.PreferredLocation);

        var reloaded = await fx.Service.GetProfileAsync(register.Data.UserId);
        Assert.Equal("Senior Marketing Specialist", reloaded.Data!.Candidate!.Position);
        Assert.Equal("Growth lead with SEO focus.", reloaded.Data.Candidate.Summary);
    }

    private static Task<ServiceResult<RegisteredAccountResponse>> RegisterCandidateAsync(
        TestFixture fx, string email = "candidate@example.com") =>
        fx.Service.RegisterAsync(new RegisterAccountRequest
        {
            Email = email,
            Password = "Str0ng!Pass1",
            FullName = "Candidate",
            AccountType = AccountType.Candidate
        });
}
