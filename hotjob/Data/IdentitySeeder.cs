using hotjob.Models.Users;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace hotjob.Data;

/// <summary>Role names used across the application.</summary>
public static class AppRoles
{
    public const string Admin = "Admin";
    public const string Candidate = "Candidate";
    public const string Employer = "Employer";
}

/// <summary>Strongly-typed development seed settings. Bind from configuration; never hardcode credentials.</summary>
public sealed class SeedOptions
{
    public const string SectionName = "Seed";

    /// <summary>Explicit opt-in to identity/demo seeding outside Development.</summary>
    public bool Enabled { get; set; }

    public List<SeedAdminAccount> Admins { get; set; } = [];

    /// <summary>Admin email used for the initial admin account.</summary>
    public string AdminEmail { get; set; } = string.Empty;

    /// <summary>Admin password (provide via user-secrets or env vars, never source control).</summary>
    public string AdminPassword { get; set; } = string.Empty;

    public string CandidateEmail { get; set; } = string.Empty;

    public string CandidatePassword { get; set; } = string.Empty;

    public SeedDemoOptions? Demo { get; set; }
}

public sealed class SeedAdminAccount
{
    public string Email { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
}

public sealed class SeedDemoOptions
{
    public string CompanyName { get; set; } = string.Empty;
    public string EmployerEmail { get; set; } = string.Empty;
    public string EmployerPassword { get; set; } = string.Empty;
    public string EmployerName { get; set; } = string.Empty;
    public string CandidateEmail { get; set; } = string.Empty;
    public string CandidatePassword { get; set; } = string.Empty;
    public string CandidateName { get; set; } = string.Empty;
}

/// <summary>Seeds Identity roles and the initial admin account.</summary>
public static class IdentitySeeder
{
    /// <summary>Creates roles and configured development users if missing. Idempotent.</summary>
    /// <param name="roleManager">Identity role manager.</param>
    /// <param name="userManager">Identity user manager.</param>
    /// <param name="seed">Admin seed settings from configuration.</param>
    /// <param name="logger">Logger to record what was seeded.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public static async Task SeedAsync(
        RoleManager<IdentityRole> roleManager,
        UserManager<ApplicationUser> userManager,
        ApplicationDbContext dbContext,
        SeedOptions seed,
        ILogger logger,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(roleManager);
        ArgumentNullException.ThrowIfNull(userManager);
        ArgumentNullException.ThrowIfNull(seed);
        ArgumentNullException.ThrowIfNull(logger);

        try
        {
            await SeedRolesAsync(roleManager, logger, cancellationToken).ConfigureAwait(false);

            // The legacy single-admin settings are honoured alongside the Admins list
            // (they were previously shadowed whenever the list was non-empty).
            var admins = seed.Admins.ToList();
            if (!string.IsNullOrWhiteSpace(seed.AdminEmail) && !string.IsNullOrWhiteSpace(seed.AdminPassword)
                && !admins.Any(admin => string.Equals(
                    admin.Email?.Trim(), seed.AdminEmail.Trim(), StringComparison.OrdinalIgnoreCase)))
            {
                admins.Add(new SeedAdminAccount { Email = seed.AdminEmail, Password = seed.AdminPassword });
            }

            if (admins.Count == 0)
            {
                logger.LogWarning(
                    "Identity roles were seeded, but no admin account was configured in {Section}:Admins.",
                    SeedOptions.SectionName);
            }
            foreach (var adminSeed in admins.Where(admin =>
                         !string.IsNullOrWhiteSpace(admin.Email) &&
                         !string.IsNullOrWhiteSpace(admin.Password)))
            {
                var existingAdmin = await userManager.FindByEmailAsync(adminSeed.Email).ConfigureAwait(false);
                if (existingAdmin is null)
                {
                    var admin = new ApplicationUser
                    {
                        UserName = adminSeed.Email,
                        Email = adminSeed.Email,
                        EmailConfirmed = true
                    };
                    (await userManager.CreateAsync(admin, adminSeed.Password).ConfigureAwait(false)).ThrowIfFailed();
                    (await userManager.AddToRoleAsync(admin, AppRoles.Admin).ConfigureAwait(false)).ThrowIfFailed();
                    logger.LogInformation("Seeded admin account {Email}.", adminSeed.Email);
                }
                else if (!await userManager.IsInRoleAsync(existingAdmin, AppRoles.Admin).ConfigureAwait(false))
                {
                    // Repair a crash between CreateAsync and AddToRoleAsync.
                    await EnsureRoleAsync(userManager, dbContext, existingAdmin, AppRoles.Admin, logger, adminSeed.Email).ConfigureAwait(false);
                    logger.LogInformation("Repaired missing Admin role for {Email}.", adminSeed.Email);
                }
            }

            if (string.IsNullOrWhiteSpace(seed.CandidateEmail) || string.IsNullOrWhiteSpace(seed.CandidatePassword))
            {
                logger.LogWarning(
                    "The candidate account was skipped because {Section}:CandidateEmail and {Section}:CandidatePassword are not configured.",
                    SeedOptions.SectionName,
                    SeedOptions.SectionName);
                return;
            }

            var candidateUser = await userManager.FindByEmailAsync(seed.CandidateEmail).ConfigureAwait(false);
            if (candidateUser is null)
            {
                candidateUser = new ApplicationUser
                {
                    UserName = seed.CandidateEmail,
                    Email = seed.CandidateEmail,
                    EmailConfirmed = true
                };
                (await userManager.CreateAsync(candidateUser, seed.CandidatePassword).ConfigureAwait(false)).ThrowIfFailed();
                (await userManager.AddToRoleAsync(candidateUser, AppRoles.Candidate).ConfigureAwait(false)).ThrowIfFailed();
                dbContext.Candidates.Add(new Candidate
                {
                    UserId = candidateUser.Id,
                    FullName = "Demo Candidate"
                });
                await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                logger.LogInformation("Seeded candidate account {Email}.", seed.CandidateEmail);
            }
            else
            {
                // Repair a crash between CreateAsync, AddToRoleAsync and the profile insert.
                if (!await userManager.IsInRoleAsync(candidateUser, AppRoles.Candidate).ConfigureAwait(false))
                {
                    await EnsureRoleAsync(userManager, dbContext, candidateUser, AppRoles.Candidate, logger, seed.CandidateEmail).ConfigureAwait(false);
                }
                if (!await dbContext.Candidates.AnyAsync(c => c.UserId == candidateUser.Id, cancellationToken).ConfigureAwait(false))
                {
                    dbContext.Candidates.Add(new Candidate { UserId = candidateUser.Id, FullName = "Demo Candidate" });
                    try
                    {
                        await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                        logger.LogInformation("Repaired missing candidate profile for {Email}.", seed.CandidateEmail);
                    }
                    catch (DbUpdateException)
                    {
                        // Another instance seeded the profile concurrently; the unique UserId index kept one row.
                        dbContext.ChangeTracker.Clear();
                        logger.LogWarning("Candidate profile repair for {Email} raced another instance; continuing.", seed.CandidateEmail);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Identity seeding failed.");
            throw;
        }
    }

    // Multi-instance startup: a rival instance may add the role between our check and insert.
    // Duplicate-role results and unique violations there are success-equivalent, not startup failures.
    private static async Task EnsureRoleAsync(
        UserManager<ApplicationUser> userManager, ApplicationDbContext dbContext, ApplicationUser user, string role, ILogger logger, string email)
    {
        try
        {
            var result = await userManager.AddToRoleAsync(user, role).ConfigureAwait(false);
            if (!result.Succeeded
                && result.Errors.Any(error => error.Code == "UserAlreadyInRole"
                    || error.Description.Contains("already", StringComparison.OrdinalIgnoreCase)))
            {
                logger.LogWarning("Role {Role} for {Email} was added by a concurrent instance; continuing.", role, email);
                return;
            }
            result.ThrowIfFailed();
        }
        catch (DbUpdateException)
        {
            // A failed role insert can leave a poisoned tracked user that poisons the next SaveChanges.
            dbContext.ChangeTracker.Clear();
            logger.LogWarning("Role repair for {Email} raced another instance; continuing.", email);
        }
    }

    /// <summary>Creates the application roles if missing. Safe to run in every environment.</summary>
    public static async Task SeedRolesAsync(
        RoleManager<IdentityRole> roleManager,
        ILogger logger,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(roleManager);
        ArgumentNullException.ThrowIfNull(logger);

        foreach (var role in new[] { AppRoles.Admin, AppRoles.Candidate, AppRoles.Employer })
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!await roleManager.RoleExistsAsync(role).ConfigureAwait(false))
            {
                var result = await roleManager.CreateAsync(new IdentityRole(role)).ConfigureAwait(false);
                result.ThrowIfFailed();
                logger.LogInformation("Created role {Role}.", role);
            }
        }
    }

    private static void ThrowIfFailed(this IdentityResult result)
    {
        if (!result.Succeeded)
            throw new InvalidOperationException(string.Join("; ", result.Errors.Select(e => e.Description)));
    }
}
