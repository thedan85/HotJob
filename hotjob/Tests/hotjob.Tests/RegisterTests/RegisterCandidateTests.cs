using hotjob.Data;
using hotjob.DTOs.Authentication;
using hotjob.Models.Users;
using hotjob.Services.Common;
using hotjob.Tests.Support;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace hotjob.Tests;

public sealed class RegisterCandidateTests
{
    private static RegisterAccountRequest ValidCandidate(string email = "cand@example.com") => new()
    {
        Email = email,
        Password = "Str0ng!Pass1",
        FullName = "Test Candidate",
        AccountType = AccountType.Candidate
    };

    [Fact]
    public async Task RegisterCandidate_HappyPath_CreatesUserCandidateAndRole()
    {
        await using var fx = await TestFixture.CreateAsync();

        var result = await fx.Service.RegisterAsync(ValidCandidate());

        Assert.True(result.Success);
        Assert.NotNull(result.Data);
        Assert.Equal("cand@example.com", result.Data.Email);
        Assert.True(result.Data.HasCandidateProfile);
        Assert.False(result.Data.HasEmployerProfile);
        Assert.Null(result.Data.CompanyProfileId);
        Assert.False(string.IsNullOrWhiteSpace(result.Data.UserId));

        // DB state assertions
        var user = await fx.UserManager.FindByEmailAsync("cand@example.com");
        Assert.NotNull(user);
        Assert.True(user.IsActive);
        Assert.True(await fx.UserManager.IsInRoleAsync(user, AppRoles.Candidate));

        var candidate = await fx.Db.Candidates.SingleOrDefaultAsync(c => c.UserId == user.Id);
        Assert.NotNull(candidate);
        Assert.Equal("Test Candidate", candidate.FullName);
    }

    [Fact]
    public async Task RegisterCandidate_TrimsEmailAndFullName()
    {
        await using var fx = await TestFixture.CreateAsync();
        var req = ValidCandidate("  spaced@example.com  ");
        req.FullName = "  Padded Name  ";

        var result = await fx.Service.RegisterAsync(req);

        Assert.True(result.Success);
        Assert.Equal("spaced@example.com", result.Data!.Email);
        var user = await fx.UserManager.FindByEmailAsync("spaced@example.com");
        Assert.NotNull(user);
        var candidate = await fx.Db.Candidates.SingleAsync(c => c.UserId == user.Id);
        Assert.Equal("Padded Name", candidate.FullName);
    }

    [Fact]
    public async Task RegisterCandidate_DuplicateEmail_ReturnsGenericAccepted()
    {
        await using var fx = await TestFixture.CreateAsync();
        var first = await fx.Service.RegisterAsync(ValidCandidate("dup@example.com"));
        Assert.True(first.Success);

        var second = await fx.Service.RegisterAsync(ValidCandidate("dup@example.com"));

        // Indistinguishable from a fresh acceptance: no enumeration oracle.
        Assert.True(second.Success, string.Join("; ", second.Errors));
        Assert.Equal(first.Data!.Email, second.Data!.Email);
        Assert.Equal(first.Data.HasCandidateProfile, second.Data.HasCandidateProfile);
        Assert.Equal(first.Data.HasEmployerProfile, second.Data.HasEmployerProfile);
        Assert.Empty(second.Errors);
        Assert.Equal(1, await fx.Db.Users.CountAsync(u => u.Email == "dup@example.com"));
        Assert.Equal(1, await fx.Db.Candidates.CountAsync());
    }

    [Fact]
    public async Task RegisterCandidate_DuplicateEmail_DifferentCase_ReturnsGenericAccepted()
    {
        await using var fx = await TestFixture.CreateAsync();
        var first = await fx.Service.RegisterAsync(ValidCandidate("Case@Test.com"));
        Assert.True(first.Success);

        var second = await fx.Service.RegisterAsync(ValidCandidate("case@test.com"));

        Assert.True(second.Success, string.Join("; ", second.Errors));
        Assert.Equal(1, await fx.Db.Users.CountAsync());
    }

    [Fact]
    public async Task RegisterCandidate_DuplicateOfEmployerAccount_LeaksNothingFromExistingRow()
    {
        await using var fx = await TestFixture.CreateAsync();
        var employer = await fx.Service.RegisterAsync(new RegisterAccountRequest
        {
            Email = "boss-dup@example.com",
            Password = "Str0ng!Pass1",
            FullName = "Boss Person",
            AccountType = AccountType.Employer,
            CompanyName = "Boss Dup Co"
        });
        Assert.True(employer.Success, string.Join("; ", employer.Errors));

        var second = await fx.Service.RegisterAsync(ValidCandidate("boss-dup@example.com"));

        Assert.True(second.Success, string.Join("; ", second.Errors));
        Assert.True(Guid.TryParse(second.Data!.UserId, out _), $"UserId should be Guid-formatted, got '{second.Data.UserId}'");
        Assert.Equal("boss-dup@example.com", second.Data.Email);
        Assert.True(second.Data.HasCandidateProfile);
        Assert.False(second.Data.HasEmployerProfile);
        Assert.Null(second.Data.CompanyProfileId);
    }

    [Fact]
    public async Task RegisterEmployerForm_DuplicateOfCandidateAccount_LeaksNothing()
    {
        await using var fx = await TestFixture.CreateAsync();
        var first = await fx.Service.RegisterAsync(ValidCandidate("cand-boss@example.com"));
        Assert.True(first.Success, string.Join("; ", first.Errors));

        var second = await fx.Service.RegisterAsync(new RegisterAccountRequest
        {
            Email = "cand-boss@example.com",
            Password = "Str0ng!Pass1",
            FullName = "Boss Person",
            AccountType = AccountType.Employer,
            CompanyName = "Sneaky Co"
        });

        Assert.True(second.Success, string.Join("; ", second.Errors));
        Assert.True(Guid.TryParse(second.Data!.UserId, out _), $"UserId should be Guid-formatted, got '{second.Data.UserId}'");
        Assert.Equal("cand-boss@example.com", second.Data.Email);
        Assert.False(second.Data.HasCandidateProfile);
        Assert.True(second.Data.HasEmployerProfile);
        Assert.Null(second.Data.CompanyProfileId);
        Assert.Equal(1, await fx.Db.Users.CountAsync());
        Assert.Equal(0, await fx.Db.Employers.CountAsync());
        Assert.Equal(0, await fx.Db.CompanyProfiles.CountAsync());
    }

    [Fact]
    public async Task RegisterEmployerForm_DuplicateOfEmployerAccount_MatchesFreshShape()
    {
        await using var fx = await TestFixture.CreateAsync();
        var fresh = await fx.Service.RegisterAsync(new RegisterAccountRequest
        {
            Email = "boss-shaped@example.com",
            Password = "Str0ng!Pass1",
            FullName = "Boss Person",
            AccountType = AccountType.Employer,
            CompanyName = "Boss Shaped Co"
        });
        Assert.True(fresh.Success, string.Join("; ", fresh.Errors));
        // Fresh response suppresses CompanyProfileId too (see AccountService).
        Assert.Null(fresh.Data!.CompanyProfileId);

        var dupNewCompany = await fx.Service.RegisterAsync(new RegisterAccountRequest
        {
            Email = "boss-shaped@example.com",
            Password = "Str0ng!Pass1",
            FullName = "Boss Person",
            AccountType = AccountType.Employer,
            CompanyName = "Another Co"
        });
        Assert.True(dupNewCompany.Success, string.Join("; ", dupNewCompany.Errors));
        Assert.True(Guid.TryParse(dupNewCompany.Data!.UserId, out _));
        Assert.Equal(fresh.Data.Email, dupNewCompany.Data.Email);
        Assert.Equal(fresh.Data.HasCandidateProfile, dupNewCompany.Data.HasCandidateProfile);
        Assert.Equal(fresh.Data.HasEmployerProfile, dupNewCompany.Data.HasEmployerProfile);
        Assert.Equal(fresh.Data.CompanyProfileId, dupNewCompany.Data.CompanyProfileId);
        Assert.Equal(fresh.Data.VerificationEmailSent, dupNewCompany.Data.VerificationEmailSent);

        var companyId = (await fx.Db.CompanyProfiles
            .SingleAsync(c => c.CompanyName == "Boss Shaped Co")).Id;
        var dupJoin = await fx.Service.RegisterAsync(new RegisterAccountRequest
        {
            Email = "boss-shaped@example.com",
            Password = "Str0ng!Pass1",
            FullName = "Boss Person",
            AccountType = AccountType.Employer,
            CompanyProfileId = companyId
        });
        Assert.True(dupJoin.Success, string.Join("; ", dupJoin.Errors));
        Assert.Equal(fresh.Data.Email, dupJoin.Data!.Email);
        Assert.Equal(fresh.Data.HasEmployerProfile, dupJoin.Data.HasEmployerProfile);
        Assert.Equal(fresh.Data.CompanyProfileId, dupJoin.Data.CompanyProfileId);

        Assert.Equal(1, await fx.Db.Users.CountAsync());
        Assert.Equal(1, await fx.Db.Employers.CountAsync());
        Assert.Equal(1, await fx.Db.CompanyProfiles.CountAsync());
    }

    [Fact]
    public async Task Register_Duplicate_RunsOneDummyHash_AndMatchesFreshShape()
    {
        await using var fx = await TestFixture.CreateAsync();
        var first = await fx.Service.RegisterAsync(ValidCandidate("timing@example.com"));
        Assert.True(first.Success, string.Join("; ", first.Errors));

        var counting = new CountingPasswordHasher();
        fx.UserManager.PasswordHasher = counting;

        var second = await fx.Service.RegisterAsync(ValidCandidate("timing@example.com"));

        Assert.True(second.Success, string.Join("; ", second.Errors));
        // Exactly one PBKDF2 hash on the duplicate path, like fresh CreateAsync.
        Assert.Equal(1, counting.HashCount);
        Assert.Equal(0, counting.VerifyCount);
        Assert.True(Guid.TryParse(second.Data!.UserId, out _));
        Assert.Equal(first.Data!.Email, second.Data!.Email);
        Assert.Equal(first.Data.HasCandidateProfile, second.Data.HasCandidateProfile);
        Assert.Equal(first.Data.HasEmployerProfile, second.Data.HasEmployerProfile);
        Assert.Equal(first.Data.CompanyProfileId, second.Data.CompanyProfileId);
        Assert.Equal(first.Data.VerificationEmailSent, second.Data.VerificationEmailSent);

        counting.HashCount = 0;
        var employerForm = await fx.Service.RegisterAsync(new RegisterAccountRequest
        {
            Email = "timing@example.com",
            Password = "Str0ng!Pass1",
            FullName = "Boss Person",
            AccountType = AccountType.Employer,
            CompanyName = "Timing Co"
        });
        Assert.True(employerForm.Success, string.Join("; ", employerForm.Errors));
        Assert.Equal(1, counting.HashCount);
        Assert.True(employerForm.Data!.HasEmployerProfile);
        Assert.Null(employerForm.Data.CompanyProfileId);
    }

    private sealed class CountingPasswordHasher : IPasswordHasher<ApplicationUser>
    {
        private readonly IPasswordHasher<ApplicationUser> inner = new PasswordHasher<ApplicationUser>();
        public int HashCount;
        public int VerifyCount;
        public string HashPassword(ApplicationUser user, string password)
        {
            HashCount++;
            return inner.HashPassword(user, password);
        }
        public PasswordVerificationResult VerifyHashedPassword(ApplicationUser user, string hashedPassword, string providedPassword)
        {
            VerifyCount++;
            return inner.VerifyHashedPassword(user, hashedPassword, providedPassword);
        }
    }

    [Fact]
    public async Task RegisterCandidate_NoCandidateDuplicatedOnRetry()
    {
        await using var fx = await TestFixture.CreateAsync();
        await fx.Service.RegisterAsync(ValidCandidate("once@example.com"));
        await fx.Service.RegisterAsync(ValidCandidate("once@example.com"));

        Assert.Equal(1, await fx.Db.Candidates.CountAsync());
        Assert.Equal(1, await fx.Db.Users.CountAsync(u => u.Email == "once@example.com"));
    }
}
