using System.Data.Common;
using System.Security.Claims;
using hotjob.DTOs.Notifications;
using hotjob.Data;
using hotjob.Models;
using hotjob.Models.Admin;
using hotjob.Models.Users;
using hotjob.Services.Admin;
using hotjob.Services.Common;
using hotjob.Services.Notifications;
using hotjob.Tests.Support;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace hotjob.Tests.NotificationTests;

/// <summary>
/// Input, audience and authorization contracts for the synchronous admin broadcast sender.
/// Multi-scope tests use named SQLite connections so every context owns its own connection.
/// </summary>
public sealed class AdminBroadcastTests
{
    [Theory]
    [InlineData("empty-key", false)]
    [InlineData("lower-audience", false)]
    [InlineData("unknown-audience", false)]
    [InlineData("padded-audience", false)]
    [InlineData("blank-title", false)]
    [InlineData("title-201", false)]
    [InlineData("padded-title-201", false)]
    [InlineData("title-200", true)]
    [InlineData("padded-title-200", true)]
    [InlineData("blank-content", false)]
    [InlineData("content-2001", false)]
    [InlineData("padded-content-2001", false)]
    [InlineData("content-2000", true)]
    [InlineData("padded-content-2000", true)]
    public async Task Send_ValidatesExactAudienceAndTrimmedLimits(string scenario, bool valid)
    {
        await using var fx = await BroadcastTestSupport.CreateAsync();
        await BroadcastTestSupport.SignInAdminAsync(fx);
        await BroadcastTestSupport.SeedUserAsync(fx, "candidate", AppRoles.Candidate);
        var push = new RecordingBroadcaster();

        var request = BroadcastTestSupport.Request();
        var expectedTitle = request.Title;
        var expectedContent = request.Content;
        switch (scenario)
        {
            case "empty-key":
                request.RequestId = Guid.Empty;
                break;
            case "lower-audience":
                request.Audience = "candidate";
                break;
            case "unknown-audience":
                request.Audience = "Everyone";
                break;
            case "padded-audience":
                request.Audience = " All ";
                break;
            case "blank-title":
                request.Title = "   ";
                break;
            case "title-201":
                request.Title = new string('a', 201);
                break;
            case "padded-title-201":
                request.Title = " " + new string('a', 201) + " ";
                break;
            case "title-200":
                request.Title = new string('a', 200);
                expectedTitle = request.Title;
                break;
            case "padded-title-200":
                request.Title = " " + new string('a', 200) + " ";
                expectedTitle = new string('a', 200);
                break;
            case "blank-content":
                request.Content = "   ";
                break;
            case "content-2001":
                request.Content = new string('c', 2001);
                break;
            case "padded-content-2001":
                request.Content = " " + new string('c', 2001) + " ";
                break;
            case "content-2000":
                request.Content = new string('c', 2000);
                expectedContent = request.Content;
                break;
            case "padded-content-2000":
                request.Content = " " + new string('c', 2000) + " ";
                expectedContent = new string('c', 2000);
                break;
            default:
                throw new InvalidOperationException(scenario);
        }

        var result = await BroadcastTestSupport.Service(fx, push).SendAsync(request);

        Assert.Equal(valid, result.Success);
        if (valid)
        {
            Assert.Null(result.ErrorType);
            var submission = Assert.Single(await fx.Db.NotificationBroadcasts.AsNoTracking().ToListAsync());
            Assert.Equal(expectedTitle, submission.Title);
            Assert.Equal(expectedContent, submission.Content);
            Assert.NotEmpty(push.UserIds);
        }
        else
        {
            Assert.Equal(ServiceErrorType.Validation, result.ErrorType);
            await BroadcastTestSupport.AssertNoBroadcastRowsAsync(fx);
            Assert.Empty(push.UserIds);
        }
    }

    [Theory]
    [InlineData("anonymous")]
    [InlineData("non-admin")]
    [InlineData("removed-db-role")]
    [InlineData("disabled-actor")]
    [InlineData("missing-email")]
    public async Task Send_RequiresActiveDatabaseAdmin(string scenario)
    {
        await using var fx = await BroadcastTestSupport.CreateAsync();
        var push = new RecordingBroadcaster();
        var request = BroadcastTestSupport.Request();

        switch (scenario)
        {
            case "anonymous":
                break;
            case "non-admin":
            {
                var user = await fx.SeedUserAsync($"candidate-{Guid.NewGuid():N}@example.com");
                fx.HttpContextAccessor.HttpContext = new DefaultHttpContext
                {
                    User = BroadcastTestSupport.Principal(user.Id, user.Email!, AppRoles.Candidate)
                };
                break;
            }
            case "removed-db-role":
            {
                var admin = await fx.SeedUserAsync($"admin-{Guid.NewGuid():N}@example.com", role: AppRoles.Admin);
                fx.SignInAdmin(admin.Id, admin.Email!);
                Assert.True((await fx.UserManager.RemoveFromRoleAsync(admin, AppRoles.Admin)).Succeeded);
                break;
            }
            case "disabled-actor":
            {
                var admin = await fx.SeedUserAsync($"admin-{Guid.NewGuid():N}@example.com", role: AppRoles.Admin);
                fx.SignInAdmin(admin.Id, admin.Email!);
                admin.IsActive = false;
                Assert.True((await fx.UserManager.UpdateAsync(admin)).Succeeded);
                break;
            }
            case "missing-email":
            {
                var admin = await fx.SeedUserAsync($"admin-{Guid.NewGuid():N}@example.com", role: AppRoles.Admin);
                fx.HttpContextAccessor.HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                        [new Claim(ClaimTypes.NameIdentifier, admin.Id), new Claim(ClaimTypes.Role, AppRoles.Admin)],
                        "TestJwt"))
                };
                break;
            }
            default:
                throw new InvalidOperationException(scenario);
        }

        var result = await BroadcastTestSupport.Service(fx, push).SendAsync(request);

        Assert.Equal(ServiceErrorType.Unauthorized, result.ErrorType);
        Assert.False(result.Success);
        await BroadcastTestSupport.AssertNoBroadcastRowsAsync(fx);
        Assert.Empty(push.UserIds);
    }

    [Theory]
    [InlineData("All")]
    [InlineData("Candidate")]
    [InlineData("Employer")]
    public async Task Audiences_AreDatabaseRoleSnapshots(string audience)
    {
        await using var fx = await BroadcastTestSupport.CreateAsync();
        var admin = await BroadcastTestSupport.SignInAdminAsync(fx);
        var candidate = await BroadcastTestSupport.SeedUserAsync(fx, "candidate", AppRoles.Candidate);
        var employer = await BroadcastTestSupport.SeedUserAsync(fx, "employer", AppRoles.Employer);
        var dual = await BroadcastTestSupport.SeedUserAsync(fx, "dual", AppRoles.Candidate, AppRoles.Employer);
        var disabled = await BroadcastTestSupport.SeedUserAsync(fx, "disabled", AppRoles.Candidate, AppRoles.Employer);
        disabled.IsActive = false;
        Assert.True((await fx.UserManager.UpdateAsync(disabled)).Succeeded);

        var company = new CompanyProfile { CompanyName = $"Broadcast Co {Guid.NewGuid():N}", Status = CompanyStatus.Approved };
        fx.Db.CompanyProfiles.Add(company);
        await fx.Db.SaveChangesAsync();
        fx.Db.Employers.AddRange(
            new Employer { UserId = employer.Id, CompanyProfileId = company.Id, FullName = "Pending", MembershipStatus = MembershipStatus.Pending },
            new Employer { UserId = dual.Id, CompanyProfileId = company.Id, FullName = "Rejected", MembershipStatus = MembershipStatus.Rejected });
        await fx.Db.SaveChangesAsync();

        var push = new RecordingBroadcaster();
        var request = BroadcastTestSupport.Request(audience: audience);
        var result = await BroadcastTestSupport.Service(fx, push).SendAsync(request);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        var expected = audience switch
        {
            "All" => new[] { candidate.Id, employer.Id, dual.Id },
            "Candidate" => new[] { candidate.Id, dual.Id },
            _ => new[] { employer.Id, dual.Id }
        };
        var copied = await fx.Db.Notifications.AsNoTracking()
            .Where(n => n.BroadcastId == result.Data!.BroadcastId)
            .Select(n => n.UserId)
            .ToListAsync();
        Assert.Equal(expected.OrderBy(x => x), copied.OrderBy(x => x));
        Assert.Equal(copied.Count, copied.Distinct().Count());
        Assert.Equal(expected.OrderBy(x => x), push.UserIds.OrderBy(x => x));
        Assert.Equal(result.Data!.RecipientCount, copied.Count);
        var activeIds = await fx.Db.Users.Select(u => u.Id).ToListAsync();
        Assert.All(copied, id => Assert.Contains(id, activeIds));
    }

    [Fact]
    public async Task EmptyRoleAudience_IsValidationWithNoSideEffects()
    {
        await using var fx = await BroadcastTestSupport.CreateAsync();
        await BroadcastTestSupport.SignInAdminAsync(fx);
        var push = new RecordingBroadcaster();

        var result = await BroadcastTestSupport.Service(fx, push)
            .SendAsync(BroadcastTestSupport.Request(audience: "Employer"));

        Assert.Equal(ServiceErrorType.Validation, result.ErrorType);
        await BroadcastTestSupport.AssertNoBroadcastRowsAsync(fx);
        Assert.Empty(push.UserIds);
    }

    [Theory]
    [InlineData(10000, true)]
    [InlineData(10001, false)]
    public async Task RecipientLimit_IsAtomic(int totalRecipients, bool succeeds)
    {
        var batches = new BatchObservingInterceptor();
        await using var fx = await BroadcastTestSupport.CreateAsync(
            services => services.AddDbContext<ApplicationDbContext>(options => options.AddInterceptors(batches)));
        var admin = await BroadcastTestSupport.SignInAdminAsync(fx);

        var extraUsers = Enumerable.Range(0, totalRecipients)
            .Select(i =>
            {
                var email = $"recipient-{i:D5}-{Guid.NewGuid():N}@example.com";
                return new ApplicationUser
                {
                    UserName = email,
                    Email = email,
                    NormalizedUserName = email.ToUpperInvariant(),
                    NormalizedEmail = email.ToUpperInvariant(),
                    EmailConfirmed = true,
                    IsActive = true
                };
            })
            .ToList();
        fx.Db.Users.AddRange(extraUsers);
        await fx.Db.SaveChangesAsync();
        // "All" reaches Candidate role holders only; the pure admin is not a recipient.
        if (!await fx.RoleManager.RoleExistsAsync(AppRoles.Candidate))
            Assert.True((await fx.RoleManager.CreateAsync(new Microsoft.AspNetCore.Identity.IdentityRole(AppRoles.Candidate))).Succeeded);
        var candidateRoleId = await fx.Db.Roles.Where(role => role.Name == AppRoles.Candidate).Select(role => role.Id).SingleAsync();
        fx.Db.UserRoles.AddRange(extraUsers.Select(user => new Microsoft.AspNetCore.Identity.IdentityUserRole<string> { UserId = user.Id, RoleId = candidateRoleId }));
        await fx.Db.SaveChangesAsync();
        batches.Arm();

        var push = new RecordingBroadcaster();
        var result = await BroadcastTestSupport.Service(fx, push).SendAsync(BroadcastTestSupport.Request());

        Assert.Equal(succeeds, result.Success);
        if (succeeds)
        {
            Assert.Equal(10000, result.Data!.RecipientCount);
            Assert.Equal(10000, await fx.Db.Notifications.CountAsync());
            Assert.Single(await fx.Db.NotificationBroadcasts.AsNoTracking().ToListAsync());
            Assert.Equal(10000, push.UserIds.Count);
            Assert.Equal(Enumerable.Repeat(500, 20), batches.BatchSizes);
            Assert.True(batches.AllHadTransaction);
        }
        else
        {
            Assert.Equal(ServiceErrorType.Conflict, result.ErrorType);
            await BroadcastTestSupport.AssertNoBroadcastRowsAsync(fx);
            Assert.Empty(push.UserIds);
            Assert.Empty(batches.BatchSizes);
        }

        Assert.True(await fx.Db.Users.AnyAsync(u => u.Id == admin.Id));
    }

    private sealed class BatchObservingInterceptor : SaveChangesInterceptor
    {
        private int armed;

        public List<int> BatchSizes { get; } = [];
        public bool AllHadTransaction { get; private set; } = true;

        public void Arm() => Interlocked.Exchange(ref armed, 1);

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.CompareExchange(ref armed, 0, 0) == 1)
            {
                var db = eventData.Context!;
                var added = db.ChangeTracker.Entries<Notification>().Count(e => e.State == EntityState.Added);
                if (added > 0)
                {
                    BatchSizes.Add(added);
                    if (db.Database.CurrentTransaction is null)
                        AllHadTransaction = false;
                }
            }

            return ValueTask.FromResult(result);
        }
    }
}

internal static class BroadcastTestSupport
{
    internal static readonly DateTimeOffset Clock = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

    internal static string NamedConnection() =>
        $"Data Source=admin-broadcast-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";

    internal static Task<TestFixture> CreateAsync(Action<IServiceCollection>? configure = null) =>
        TestFixture.CreateAsync(configure, NamedConnection());

    internal static IAdminBroadcastService Service(
        TestFixture fx,
        INotificationBroadcaster push,
        TimeProvider? clock = null) =>
        new TransactionalAdminBroadcastService(
            fx.Services.GetRequiredService<IServiceScopeFactory>(),
            fx.CreateAuditService(),
            clock ?? new FakeTimeProvider(Clock),
            push,
            NullLogger<TransactionalAdminBroadcastService>.Instance);

    internal static CreateBroadcastRequest Request(
        Guid? requestId = null,
        string audience = "All",
        string title = "Team update",
        string content = "Hello everyone") => new()
    {
        RequestId = requestId ?? Guid.NewGuid(),
        Audience = audience,
        Title = title,
        Content = content
    };

    internal static async Task<ApplicationUser> SignInAdminAsync(TestFixture fx, string? email = null)
    {
        var admin = await fx.SeedUserAsync(
            email ?? $"admin-{Guid.NewGuid():N}@example.com", "Str0ng!Pass1", AppRoles.Admin);
        // HttpContextAccessor is AsyncLocal: setting it inside an async helper is lost to the caller.
        // The circuit provider is a plain field and survives the helper boundary.
        fx.SignInAdminOnCircuit(admin.Id, admin.Email!);
        return admin;
    }

    internal static async Task<ApplicationUser> SeedUserAsync(
        TestFixture fx,
        string prefix,
        params string[] roles)
    {
        var user = await fx.SeedUserAsync(
            $"{prefix}-{Guid.NewGuid():N}@example.com",
            "Str0ng!Pass1",
            roles.FirstOrDefault() ?? AppRoles.Candidate);
        foreach (var role in roles.Skip(1))
            Assert.True((await fx.UserManager.AddToRoleAsync(user, role)).Succeeded);
        return user;
    }

    internal static ClaimsPrincipal Principal(string userId, string email, string role) =>
        new(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, userId),
                new Claim(ClaimTypes.Email, email),
                new Claim(ClaimTypes.Role, role)
            ],
            "TestJwt"));

    internal static async Task AssertNoBroadcastRowsAsync(TestFixture fx)
    {
        Assert.Empty(await fx.Db.NotificationBroadcasts.AsNoTracking().ToListAsync());
        Assert.Empty(await fx.Db.Notifications.AsNoTracking().ToListAsync());
        Assert.Empty(await fx.Db.AdminAuditLogs.AsNoTracking().ToListAsync());
    }
}
