using System.Data.Common;
using hotjob.Data;
using hotjob.DTOs.Admin;
using hotjob.DTOs.Authentication;
using hotjob.Models.Users;
using hotjob.Services.Admin;
using hotjob.Services.Candidate;
using hotjob.Services.Common;
using hotjob.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace hotjob.Tests;

/// <summary>
/// Race between an account writer's pre-transaction read and its save: the admin
/// erasure commits in that gap (separate fixture, fired when the writer's
/// transaction starts) and the writer must fail with Conflict writing no PII.
/// </summary>
public sealed class AccountErasureRaceTests
{
    [Fact]
    public async Task Upgrade_ErasedBetweenReadAndSave_ConflictAndNoEmployerPii()
    {
        await using var setup = await CreateRaceAsync("upgrade-race@example.com", "Candidate Person");

        var result = await setup.Racing.Service.UpgradeToEmployerAsync(setup.UserId, new UpgradeToEmployerRequest
        {
            FullName = "Candidate Person",
            Position = "CTO",
            CompanyName = "Sneaky Co"
        });

        Assert.True(setup.Erased()?.Success, "erasure winner must commit in the read/save gap");
        Assert.Equal(1, setup.Race.Runs);
        Assert.False(result.Success);
        Assert.Equal(ServiceErrorType.Conflict, result.ErrorType);
        Assert.False(await setup.Racing.Db.Employers.AsNoTracking()
            .AnyAsync(employer => employer.UserId == setup.UserId));
        Assert.False(await setup.Racing.Db.CompanyProfiles.AsNoTracking()
            .AnyAsync(company => company.CompanyName == "Sneaky Co"));
        var employerRoles = await setup.Racing.Db.UserRoles.AsNoTracking()
            .Join(setup.Racing.Db.Roles,
                userRole => userRole.RoleId, role => role.Id,
                (userRole, role) => new { userRole.UserId, role.Name })
            .CountAsync(row => row.UserId == setup.UserId && row.Name == AppRoles.Employer);
        Assert.Equal(0, employerRoles);
    }

    [Fact]
    public async Task UpdateProfile_ErasedBetweenReadAndSave_ConflictAndCandidateStaysPlaceholder()
    {
        await using var setup = await CreateRaceAsync("profile-race@example.com", "Candidate Person");

        var result = await setup.Racing.Service.UpdateProfileAsync(setup.UserId, new UpdateProfileRequest
        {
            FullName = "Resurrected Name",
            Address = "1 Hidden Street"
        });

        Assert.True(setup.Erased()?.Success, "erasure winner must commit in the read/save gap");
        Assert.Equal(1, setup.Race.Runs);
        Assert.False(result.Success);
        Assert.Equal(ServiceErrorType.Conflict, result.ErrorType);

        var candidate = await setup.Racing.Db.Candidates.AsNoTracking()
            .SingleAsync(row => row.UserId == setup.UserId);
        Assert.Equal(AdminPrivacyService.AnonymizedName, candidate.FullName);
        Assert.Null(candidate.Address);
        var user = await setup.Racing.Db.Users.AsNoTracking().SingleAsync(row => row.Id == setup.UserId);
        Assert.True(AdminPrivacyService.IsAnonymizedEmail(user.Email));
        Assert.False(user.IsActive);
    }

    /// <summary>
    /// Seeds a candidate, then arms an interceptor on the racing fixture so the real
    /// admin erasure (separate fixture/context) commits exactly when the writer's
    /// transaction starts: after its pre-transaction reads, before its in-tx recheck.
    /// </summary>
    private static async Task<ErasureRace> CreateRaceAsync(string email, string fullName)
    {
        var connectionString = $"Data Source=account-erasure-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        var seedFx = await TestFixture.CreateAsync(sqliteConnectionString: connectionString);
        var register = await seedFx.Service.RegisterAsync(new RegisterAccountRequest
        {
            Email = email,
            Password = "Str0ng!Pass1",
            FullName = fullName,
            AccountType = AccountType.Candidate
        });
        Assert.True(register.Success, string.Join("; ", register.Errors));
        var userId = register.Data!.UserId;

        var winnerFx = await TestFixture.CreateAsync(sqliteConnectionString: connectionString);
        var admin = await winnerFx.SeedUserAsync($"admin-{Guid.NewGuid():N}@example.com", role: AppRoles.Admin);
        winnerFx.SignInAdminOnCircuit(admin.Id, admin.Email!);

        ServiceResult<AdminAnonymizeResultDto>? erased = null;
        var race = new RunOnceOnTransactionStartInterceptor(async () =>
        {
            var privacy = new AdminPrivacyService(
                winnerFx.Db, winnerFx.CreateAuditService(), new RecordingCvStorage(),
                NullLogger<AdminPrivacyService>.Instance);
            erased = await privacy.AnonymizeCandidateAsync(userId, "Ticket race", email);
        });

        var racingFx = await TestFixture.CreateAsync(
            services => services.AddDbContext<ApplicationDbContext>(options => options.AddInterceptors(race)),
            connectionString);
        race.Arm();

        return new ErasureRace(seedFx, winnerFx, racingFx, userId, race, () => erased);
    }

    private sealed class ErasureRace(
        TestFixture seed,
        TestFixture winner,
        TestFixture racing,
        string userId,
        RunOnceOnTransactionStartInterceptor race,
        Func<ServiceResult<AdminAnonymizeResultDto>?> erased) : IAsyncDisposable
    {
        public TestFixture Racing => racing;
        public string UserId => userId;
        public RunOnceOnTransactionStartInterceptor Race => race;
        public Func<ServiceResult<AdminAnonymizeResultDto>?> Erased => erased;

        public async ValueTask DisposeAsync()
        {
            await racing.DisposeAsync();
            await winner.DisposeAsync();
            await seed.DisposeAsync();
        }
    }

    private sealed class RecordingCvStorage : ICvFileStorage
    {
        public Task<ServiceResult<string>> SaveAsync(
            int candidateId, string? fileName, long length, Stream content, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public bool TryResolvePath(string? relativeUrl, out string fullPath)
        {
            fullPath = string.Empty;
            return false;
        }

        public Task<bool> DeleteAsync(string? relativeUrl, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);
    }

    /// <summary>Fires once, when armed, as the racing writer's transaction starts.</summary>
    private sealed class RunOnceOnTransactionStartInterceptor(Func<Task> action) : DbTransactionInterceptor
    {
        private int armed;

        public int Runs { get; private set; }

        public void Arm() => Interlocked.Exchange(ref armed, 1);

        public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
            DbConnection connection,
            TransactionStartingEventData eventData,
            InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref armed, 0) == 1)
            {
                Runs++;
                await action();
            }

            return result;
        }
    }
}
