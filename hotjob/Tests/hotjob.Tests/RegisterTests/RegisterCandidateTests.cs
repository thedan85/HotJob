using hotjob.Data;
using hotjob.DTOs.Authentication;
using hotjob.Models.Users;
using hotjob.Services.Account;
using hotjob.Services.Common;
using System.Data.Common;
using hotjob.Tests.Support;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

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
    public async Task RegisterCandidate_DuplicateEmail_ReturnsValidationError_AndLeavesExistingUserUnchanged()
    {
        await using var fx = await TestFixture.CreateAsync();
        var first = await fx.Service.RegisterAsync(ValidCandidate("dup@example.com"));
        Assert.True(first.Success);

        var duplicate = ValidCandidate("dup@example.com");
        duplicate.Password = "Str0ng!Pass2";
        duplicate.FullName = "Impostor Name";
        var second = await fx.Service.RegisterAsync(duplicate);

        Assert.False(second.Success);
        Assert.Equal(ServiceErrorType.Validation, second.ErrorType);
        Assert.Equal(["This email is already in use."], second.Errors);
        Assert.Null(second.Data);
        Assert.Equal(1, await fx.Db.Users.CountAsync(u => u.Email == "dup@example.com"));
        Assert.Equal(1, await fx.Db.Candidates.CountAsync());
        Assert.Equal("Test Candidate", (await fx.Db.Candidates.SingleAsync()).FullName);
    }

    [Fact]
    public async Task RegisterCandidate_DuplicateEmail_DifferentCase_ReturnsSameValidationError()
    {
        await using var fx = await TestFixture.CreateAsync();
        var first = await fx.Service.RegisterAsync(ValidCandidate("Case@Test.com"));
        Assert.True(first.Success);

        var second = await fx.Service.RegisterAsync(ValidCandidate("case@test.com"));

        Assert.False(second.Success);
        Assert.Equal(ServiceErrorType.Validation, second.ErrorType);
        Assert.Equal(["This email is already in use."], second.Errors);
        Assert.Equal(1, await fx.Db.Users.CountAsync());
    }

    [Fact]
    public async Task RegisterCandidate_DuplicateOfEmployerAccount_ReturnsValidationError_NoCandidateCreated()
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

        Assert.False(second.Success);
        Assert.Equal(ServiceErrorType.Validation, second.ErrorType);
        Assert.Equal(["This email is already in use."], second.Errors);
        Assert.Null(second.Data);
        Assert.Equal(1, await fx.Db.Users.CountAsync());
        Assert.Equal(0, await fx.Db.Candidates.CountAsync());
        Assert.Equal(1, await fx.Db.Employers.CountAsync());
        Assert.Equal(1, await fx.Db.CompanyProfiles.CountAsync());
        Assert.Equal("Boss Dup Co", (await fx.Db.CompanyProfiles.SingleAsync()).CompanyName);
        Assert.Equal("Boss Person", (await fx.Db.Employers.SingleAsync()).FullName);
    }

    [Fact]
    public async Task RegisterEmployerForm_DuplicateOfCandidateAccount_ReturnsValidationError_NoCompanyCreated()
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

        Assert.False(second.Success);
        Assert.Equal(ServiceErrorType.Validation, second.ErrorType);
        Assert.Equal(["This email is already in use."], second.Errors);
        Assert.Null(second.Data);
        Assert.Equal(1, await fx.Db.Users.CountAsync());
        Assert.Equal(0, await fx.Db.Employers.CountAsync());
        Assert.Equal(0, await fx.Db.CompanyProfiles.CountAsync());
        Assert.Equal("Test Candidate", (await fx.Db.Candidates.SingleAsync()).FullName);
    }

    [Fact]
    public async Task RegisterEmployerForm_DuplicateOfEmployerAccount_ReturnsValidationError_NoSecondCompany()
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

        var companyId = (await fx.Db.CompanyProfiles
            .SingleAsync(c => c.CompanyName == "Boss Shaped Co")).Id;

        var dupNewCompany = await fx.Service.RegisterAsync(new RegisterAccountRequest
        {
            Email = "boss-shaped@example.com",
            Password = "Str0ng!Pass1",
            FullName = "Boss Person",
            AccountType = AccountType.Employer,
            CompanyName = "Another Co"
        });
        Assert.False(dupNewCompany.Success);
        Assert.Equal(ServiceErrorType.Validation, dupNewCompany.ErrorType);
        Assert.Equal(["This email is already in use."], dupNewCompany.Errors);
        Assert.Null(dupNewCompany.Data);

        var dupJoin = await fx.Service.RegisterAsync(new RegisterAccountRequest
        {
            Email = "boss-shaped@example.com",
            Password = "Str0ng!Pass1",
            FullName = "Boss Person",
            AccountType = AccountType.Employer,
            CompanyProfileId = companyId
        });
        Assert.False(dupJoin.Success);
        Assert.Equal(ServiceErrorType.Validation, dupJoin.ErrorType);
        Assert.Equal(["This email is already in use."], dupJoin.Errors);
        Assert.Null(dupJoin.Data);

        Assert.Equal(1, await fx.Db.Users.CountAsync());
        Assert.Equal(1, await fx.Db.Employers.CountAsync());
        Assert.Equal(1, await fx.Db.CompanyProfiles.CountAsync());
        Assert.Equal("Boss Shaped Co", (await fx.Db.CompanyProfiles.SingleAsync()).CompanyName);
    }


    [Fact]
    public async Task Register_UniqueViolationAfterCreate_RivalCommittedOnRollback_ReturnsDuplicateEmailError()
    {
        var connectionString = $"Data Source=register-race-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        await using var winnerFx = await TestFixture.CreateAsync(sqliteConnectionString: connectionString);
        ApplicationUser? rival = null;
        var throwOnSave = new ThrowOnceOnCandidateSaveInterceptor();
        var commitOnRollback = new CommitRivalOnRollbackInterceptor(async () =>
        {
            rival = new ApplicationUser
            {
                UserName = "race@example.com",
                Email = "race@example.com",
                EmailConfirmed = false,
                IsActive = true
            };
            var created = await winnerFx.UserManager.CreateAsync(rival, "Str0ng!Pass1");
            Assert.True(created.Succeeded, string.Join("; ", created.Errors.Select(error => error.Description)));
        });
        await using var racingFx = await TestFixture.CreateAsync(
            services => services.AddDbContext<ApplicationDbContext>(
                options => options.AddInterceptors(throwOnSave, commitOnRollback)),
            connectionString);

        // CreateAsync succeeds (user insert save passes); the save that flushes the
        // added Candidate throws a unique-violation DbUpdateException, and the rival
        // registration commits in the rollback gap, like a concurrent request.
        var result = await racingFx.Service.RegisterAsync(ValidCandidate("race@example.com"));

        Assert.Equal(1, throwOnSave.Runs);
        Assert.NotNull(rival);
        Assert.False(result.Success);
        Assert.Equal(ServiceErrorType.Validation, result.ErrorType);
        Assert.Equal(["This email is already in use."], result.Errors);
        Assert.Null(result.Data);

        // Same answer as the sequential duplicate path.
        var sequential = await racingFx.Service.RegisterAsync(ValidCandidate("race@example.com"));
        Assert.False(sequential.Success);
        Assert.Equal(result.ErrorType, sequential.ErrorType);
        Assert.Equal(result.Errors, sequential.Errors);
        Assert.Null(sequential.Data);

        var stored = await racingFx.UserManager.FindByEmailAsync("race@example.com");
        Assert.NotNull(stored);
        Assert.Equal(rival!.Id, stored!.Id);
        Assert.Equal(1, await racingFx.Db.Users.CountAsync(user => user.Email == "race@example.com"));
        Assert.Equal(0, await racingFx.Db.Candidates.CountAsync());
    }

    [Fact]
    public async Task Register_IdentityReportsDuplicateOnCreate_ReturnsDuplicateEmailError()
    {
        await using var fx = await TestFixture.CreateAsync();
        var userManager = ActivatorUtilities.CreateInstance<DuplicateOnCreateUserManager>(fx.Services);
        var service = new AccountService(userManager, fx.RoleManager, fx.Db, fx.AuthService,
            NullLogger<AccountService>.Instance);

        var result = await service.RegisterAsync(ValidCandidate("raced@example.com"));

        Assert.False(result.Success);
        Assert.Equal(ServiceErrorType.Validation, result.ErrorType);
        Assert.Equal(["This email is already in use."], result.Errors);
        Assert.Null(result.Data);
        Assert.Equal(0, await fx.Db.Users.CountAsync());
        Assert.Equal(0, await fx.Db.Candidates.CountAsync());
    }

    /// <summary>Mimics a concurrent registration between the check and CreateAsync.</summary>
    private sealed class DuplicateOnCreateUserManager(
        IUserStore<ApplicationUser> store,
        IOptions<IdentityOptions> optionsAccessor,
        IPasswordHasher<ApplicationUser> passwordHasher,
        IEnumerable<IUserValidator<ApplicationUser>> userValidators,
        IEnumerable<IPasswordValidator<ApplicationUser>> passwordValidators,
        ILookupNormalizer keyNormalizer,
        IdentityErrorDescriber errors,
        IServiceProvider services,
        ILogger<UserManager<ApplicationUser>> logger)
        : UserManager<ApplicationUser>(
            store, optionsAccessor, passwordHasher, userValidators, passwordValidators,
            keyNormalizer, errors, services, logger)
    {
        public override Task<IdentityResult> CreateAsync(ApplicationUser user, string password) =>
            Task.FromResult(IdentityResult.Failed(new IdentityError
            {
                Code = "DuplicateEmail",
                Description = "Email 'raced@example.com' is already taken."
            }));
    }

    /// <summary>Throws once, on the first save carrying an Added Candidate (after CreateAsync succeeded).</summary>
    private sealed class ThrowOnceOnCandidateSaveInterceptor : SaveChangesInterceptor
    {
        private int runs;

        public int Runs => Volatile.Read(ref runs);

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<Candidate>()
                    .Any(entry => entry.State == EntityState.Added)
                && Interlocked.Exchange(ref runs, 1) == 0)
            {
                throw new DbUpdateException(
                    "Simulated unique-violation save failure.",
                    new Exception("UNIQUE constraint failed: AspNetUsers.NormalizedEmail"));
            }

            return ValueTask.FromResult(result);
        }
    }

    /// <summary>Commits the rival registration once the racing transaction has rolled back.</summary>
    private sealed class CommitRivalOnRollbackInterceptor(Func<Task> action) : DbTransactionInterceptor
    {
        public override async Task TransactionRolledBackAsync(
            DbTransaction transaction,
            TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            await action();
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
