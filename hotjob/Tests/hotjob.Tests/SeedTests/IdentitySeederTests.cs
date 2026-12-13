using hotjob.Data;
using hotjob.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace hotjob.Tests;

public sealed class IdentitySeederTests
{
    private static SeedOptions ThreeAdmins() => new()
    {
        Admins =
        [
            new SeedAdminAccount { Email = "admin1@example.com", Password = "Admin123!Pass" },
            new SeedAdminAccount { Email = "admin2@example.com", Password = "Admin123!Pass" },
            new SeedAdminAccount { Email = "admin3@example.com", Password = "Admin123!Pass" },
        ]
    };

    [Fact]
    public async Task SeedAsync_WithThreeAdmins_CreatesAllWithAdminRole()
    {
        await using var fx = await TestFixture.CreateAsync();

        await IdentitySeeder.SeedAsync(fx.RoleManager, fx.UserManager, fx.Db, ThreeAdmins(), NullLogger.Instance);

        foreach (var email in new[] { "admin1@example.com", "admin2@example.com", "admin3@example.com" })
        {
            var user = await fx.UserManager.FindByEmailAsync(email);
            Assert.NotNull(user);
            Assert.True(await fx.UserManager.IsInRoleAsync(user, AppRoles.Admin));
        }
    }

    [Fact]
    public async Task SeedAsync_SecondRun_IsIdempotent()
    {
        await using var fx = await TestFixture.CreateAsync();

        await IdentitySeeder.SeedAsync(fx.RoleManager, fx.UserManager, fx.Db, ThreeAdmins(), NullLogger.Instance);
        await IdentitySeeder.SeedAsync(fx.RoleManager, fx.UserManager, fx.Db, ThreeAdmins(), NullLogger.Instance);

        foreach (var email in new[] { "admin1@example.com", "admin2@example.com", "admin3@example.com" })
        {
            var users = await fx.UserManager.Users.CountAsync(u => u.Email == email);
            Assert.Equal(1, users);
        }
    }

    [Fact]
    public async Task SeedAsync_LegacySingleAdmin_StillSeeds()
    {
        await using var fx = await TestFixture.CreateAsync();
        var seed = new SeedOptions { AdminEmail = "legacy@example.com", AdminPassword = "Admin123!Pass" };

        await IdentitySeeder.SeedAsync(fx.RoleManager, fx.UserManager, fx.Db, seed, NullLogger.Instance);

        var user = await fx.UserManager.FindByEmailAsync("legacy@example.com");
        Assert.NotNull(user);
        Assert.True(await fx.UserManager.IsInRoleAsync(user, AppRoles.Admin));
    }

    [Fact]
    public async Task SeedAsync_LegacyAdminAlongsideConfiguredAdmins_SeedsBoth()
    {
        await using var fx = await TestFixture.CreateAsync();
        var seed = ThreeAdmins();
        seed.AdminEmail = "legacy@example.com";
        seed.AdminPassword = "Admin123!Pass";

        await IdentitySeeder.SeedAsync(fx.RoleManager, fx.UserManager, fx.Db, seed, NullLogger.Instance);

        var legacy = await fx.UserManager.FindByEmailAsync("legacy@example.com");
        Assert.NotNull(legacy);
        Assert.True(await fx.UserManager.IsInRoleAsync(legacy, AppRoles.Admin));
        var configured = await fx.UserManager.FindByEmailAsync("admin1@example.com");
        Assert.NotNull(configured);
        Assert.True(await fx.UserManager.IsInRoleAsync(configured, AppRoles.Admin));
    }

    [Fact]
    public async Task SeedRolesAsync_CreatesAllRolesAndNoUsers()
    {
        await using var fx = await TestFixture.CreateAsync();

        await IdentitySeeder.SeedRolesAsync(fx.RoleManager, NullLogger.Instance);

        Assert.True(await fx.RoleManager.RoleExistsAsync(AppRoles.Admin));
        Assert.True(await fx.RoleManager.RoleExistsAsync(AppRoles.Candidate));
        Assert.True(await fx.RoleManager.RoleExistsAsync(AppRoles.Employer));
        Assert.Equal(0, await fx.UserManager.Users.CountAsync());
    }

    [Fact]
    public async Task SeedAsync_EmptyConfig_SeedsRolesButNoUsers()
    {
        await using var fx = await TestFixture.CreateAsync();

        await IdentitySeeder.SeedAsync(fx.RoleManager, fx.UserManager, fx.Db, new SeedOptions(), NullLogger.Instance);

        Assert.True(await fx.RoleManager.RoleExistsAsync(AppRoles.Admin));
        Assert.Equal(0, await fx.UserManager.Users.CountAsync());
    }
}
