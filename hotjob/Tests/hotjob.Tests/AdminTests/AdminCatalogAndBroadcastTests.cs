using hotjob.Data;
using Microsoft.Extensions.DependencyInjection;
using hotjob.DTOs.Admin;
using hotjob.DTOs.Notifications;
using hotjob.Models;
using hotjob.Models.Admin;
using hotjob.Models.Job;
using hotjob.Models.Users;
using hotjob.Services.Admin;
using hotjob.Services.Candidate;
using hotjob.Services.Common;
using hotjob.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace hotjob.Tests.AdminTests;

/// <summary>Admin phase 3: skill categories, job category CRUD, broadcast notifications and catalog seeding.</summary>
public sealed class AdminCatalogAndBroadcastTests
{
    private const string AdminEmail = "moderator@example.com";

    private static async Task<string> SignInAdminAsync(TestFixture fx)
    {
        var admin = await fx.SeedUserAsync(AdminEmail, role: AppRoles.Admin);
        fx.SignInAdminOnCircuit(admin.Id, AdminEmail);
        return admin.Id;
    }

    private static CategoryAdminService CategoryService(TestFixture fx) => new(fx.Db, fx.CreateAuditService());

    private static TransactionalAdminBroadcastService BroadcastService(TestFixture fx) =>
        new(
            fx.Services.GetRequiredService<IServiceScopeFactory>(),
            fx.CreateAuditService(),
            TimeProvider.System,
            new RecordingBroadcaster(),
            NullLogger<TransactionalAdminBroadcastService>.Instance);

    // ------------------------------------------------------------------ A3.1 skills

    [Fact]
    public async Task SkillCategories_AreDistinctSortedAndNonEmpty()
    {
        await using var fx = await TestFixture.CreateAsync();
        fx.Db.Skills.AddRange(
            new Skill { Name = "C#", Category = "Language" },
            new Skill { Name = "Go", Category = "Language" },
            new Skill { Name = "Docker", Category = "DevOps" },
            new Skill { Name = "Teamwork", Category = null },
            new Skill { Name = "Empty", Category = "" });
        await fx.Db.SaveChangesAsync();

        var result = await fx.CreateAdminService().GetSkillCategoriesAsync();

        Assert.Equal(["DevOps", "Language"], result.Data!.ToArray());
    }

    // ------------------------------------------------------------------ A3.2 categories

    [Fact]
    public async Task Category_CreateUpdateDelete_AreAudited()
    {
        await using var fx = await TestFixture.CreateAsync();
        await SignInAdminAsync(fx);
        var service = CategoryService(fx);

        var created = await service.CreateAsync(new SaveCategoryRequest { Name = "  Game Dev ", Description = "  Games  " });
        Assert.True(created.Success, string.Join("; ", created.Errors));
        Assert.Equal(("Game Dev", "Games"), (created.Data!.Name, created.Data.Description));

        fx.Db.ChangeTracker.Clear();
        var renamed = await service.UpdateAsync(created.Data.Id, new SaveCategoryRequest { Name = "Game Development" });
        Assert.True(renamed.Success, string.Join("; ", renamed.Errors));
        Assert.Null(renamed.Data!.Description);

        fx.Db.ChangeTracker.Clear();
        Assert.True((await service.DeleteAsync(created.Data.Id)).Success);
        Assert.False(await fx.Db.JobCategories.AnyAsync());

        var logs = await fx.Db.AdminAuditLogs.AsNoTracking().OrderBy(l => l.Id).ToListAsync();
        Assert.Equal([AuditActions.CategoryCreate, AuditActions.CategoryUpdate, AuditActions.CategoryDelete], logs.Select(l => l.Action).ToArray());
        Assert.Contains("Renamed category 'Game Dev' to 'Game Development'", logs[1].Detail);
    }

    [Fact]
    public async Task Category_DuplicateNames_AreConflicts_CaseInsensitive()
    {
        await using var fx = await TestFixture.CreateAsync();
        await SignInAdminAsync(fx);
        fx.Db.JobCategories.AddRange(new JobCategory { Name = "Mobile" }, new JobCategory { Name = "Design" });
        await fx.Db.SaveChangesAsync();
        var design = await fx.Db.JobCategories.AsNoTracking().SingleAsync(c => c.Name == "Design");
        var service = CategoryService(fx);

        Assert.Equal(ServiceErrorType.Conflict, (await service.CreateAsync(new SaveCategoryRequest { Name = " mobile " })).ErrorType);
        Assert.Equal(ServiceErrorType.Conflict, (await service.UpdateAsync(design.Id, new SaveCategoryRequest { Name = "MOBILE" })).ErrorType);
        // Changing only the case of its own name is fine.
        Assert.True((await service.UpdateAsync(design.Id, new SaveCategoryRequest { Name = "design" })).Success);
    }

    [Fact]
    public async Task Category_Validation_AndNotFound()
    {
        await using var fx = await TestFixture.CreateAsync();
        await SignInAdminAsync(fx);
        var service = CategoryService(fx);

        Assert.Equal(ServiceErrorType.Validation, (await service.CreateAsync(new SaveCategoryRequest { Name = "  " })).ErrorType);
        Assert.Equal(ServiceErrorType.Validation, (await service.CreateAsync(new SaveCategoryRequest { Name = new string('x', 101) })).ErrorType);
        Assert.Equal(ServiceErrorType.Validation, (await service.CreateAsync(new SaveCategoryRequest { Name = "Ok", Description = new string('x', 501) })).ErrorType);
        Assert.Equal(ServiceErrorType.NotFound, (await service.UpdateAsync(9999, new SaveCategoryRequest { Name = "Ok" })).ErrorType);
        Assert.Equal(ServiceErrorType.NotFound, (await service.DeleteAsync(9999)).ErrorType);
        Assert.Empty(await fx.Db.AdminAuditLogs.ToListAsync());
    }

    [Fact]
    public async Task Category_UsedByAJob_CannotBeDeleted()
    {
        await using var fx = await TestFixture.CreateAsync();
        await SignInAdminAsync(fx);
        var category = new JobCategory { Name = "Backend" };
        fx.Db.JobCategories.Add(category);
        await fx.Db.SaveChangesAsync();
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var job = await MatchTestData.CreateJobAsync(fx, company.Id, []);
        fx.Db.JobCategoryMappings.Add(new JobCategoryMapping { JobPostingId = job.Id, JobCategoryId = category.Id });
        await fx.Db.SaveChangesAsync();
        fx.Db.ChangeTracker.Clear();

        var listed = Assert.Single((await CategoryService(fx).ListAsync()).Data!);
        Assert.Equal(1, listed.JobCount);

        var result = await CategoryService(fx).DeleteAsync(category.Id);

        Assert.Equal(ServiceErrorType.Conflict, result.ErrorType);
        Assert.True(await fx.Db.JobCategoryMappings.AnyAsync());
        Assert.True(await fx.Db.JobCategories.AnyAsync());
    }

    [Fact]
    public async Task Category_Search_TreatsWildcardsLiterally()
    {
        await using var fx = await TestFixture.CreateAsync();
        fx.Db.JobCategories.AddRange(
            new JobCategory { Name = "100% Remote" },
            new JobCategory { Name = "100X Remote" },
            new JobCategory { Name = "Under_score" },
            new JobCategory { Name = "UnderXscore" });
        await fx.Db.SaveChangesAsync();

        var percent = await CategoryService(fx).ListAsync("100%");
        var underscore = await CategoryService(fx).ListAsync("Under_");

        Assert.Equal(["100% Remote"], percent.Data!.Select(category => category.Name).ToArray());
        Assert.Equal(["Under_score"], underscore.Data!.Select(category => category.Name).ToArray());
    }

    // ------------------------------------------------------------------ catalog seeding

    [Fact]
    public async Task Seeder_FillsEmptyCatalog_ButDoesNotResurrectDeletedEntries()
    {
        await using var fx = await TestFixture.CreateAsync();
        await DatabaseSeeder.SeedAsync(fx.Db, NullLogger.Instance);
        var categoryCount = await fx.Db.JobCategories.CountAsync();
        var skillCount = await fx.Db.Skills.CountAsync();
        Assert.True(categoryCount > 0);
        Assert.True(skillCount > 0);

        var category = await fx.Db.JobCategories.FirstAsync();
        var skill = await fx.Db.Skills.FirstAsync();
        fx.Db.JobCategories.Remove(category);
        fx.Db.Skills.Remove(skill);
        await fx.Db.SaveChangesAsync();

        await DatabaseSeeder.SeedAsync(fx.Db, NullLogger.Instance);

        Assert.Equal(categoryCount - 1, await fx.Db.JobCategories.CountAsync());
        Assert.Equal(skillCount - 1, await fx.Db.Skills.CountAsync());
        Assert.False(await fx.Db.JobCategories.AnyAsync(c => c.Name == category.Name));
    }

    // ------------------------------------------------------------------ A3.3 broadcast

    private sealed record Directory(string CandidateUserId, string DisabledCandidateUserId, string OwnerUserId, string PendingMemberUserId, string OtherCompanyUserId, int CompanyId);

    private static async Task<Directory> SeedDirectoryAsync(TestFixture fx)
    {
        var (candidate, _) = await MatchTestData.CreateCandidateAsync(fx, "cand@example.com");
        var (disabled, _) = await MatchTestData.CreateCandidateAsync(fx, "disabled@example.com");
        (await fx.Db.Users.SingleAsync(u => u.Id == disabled.UserId)).IsActive = false;

        var acme = await MatchTestData.CreateCompanyAsync(fx);
        var owner = await MatchTestData.CreateEmployerAsync(fx, acme.Id, "owner@acme.test");
        var pending = await MatchTestData.CreateEmployerAsync(fx, acme.Id, "pending@acme.test");
        pending.IsOwner = false;
        pending.MembershipStatus = MembershipStatus.Pending;

        var globex = await MatchTestData.CreateCompanyAsync(fx);
        var other = await MatchTestData.CreateEmployerAsync(fx, globex.Id, "owner@globex.test");
        await fx.Db.SaveChangesAsync();
        fx.Db.ChangeTracker.Clear();
        return new Directory(candidate.UserId, disabled.UserId, owner.UserId, pending.UserId, other.UserId, acme.Id);
    }

    private static async Task<string[]> RecipientsOfLastBroadcastAsync(TestFixture fx) =>
        await fx.Db.Notifications.AsNoTracking()
            .Where(n => n.Kind == NotificationKinds.AdminBroadcast)
            .Select(n => n.UserId)
            .OrderBy(id => id)
            .ToArrayAsync();

    [Fact]
    public async Task Broadcast_Audiences_ReachOnlyActiveAccounts()
    {
        await using var fx = await TestFixture.CreateAsync();
        var adminId = await SignInAdminAsync(fx);
        var d = await SeedDirectoryAsync(fx);
        var service = BroadcastService(fx);

        Assert.Equal(4, (await service.CountRecipientsAsync("All", null)).Data); // candidates + employers, excludes pure admins and disabled
        Assert.Equal(1, (await service.CountRecipientsAsync("Candidate", null)).Data);
        Assert.Equal(3, (await service.CountRecipientsAsync("Employer", null)).Data);
        Assert.Equal(1, (await service.CountRecipientsAsync("Company", d.CompanyId)).Data); // pending member excluded

        var sent = await service.SendAsync(new CreateBroadcastRequest
        {
            RequestId = Guid.NewGuid(),
            Audience = "All",
            Title = "  Maintenance tonight ",
            Content = " HotJob is offline 22:00-23:00. "
        });

        Assert.True(sent.Success, string.Join("; ", sent.Errors));
        Assert.Equal(4, sent.Data!.RecipientCount);
        var recipients = await RecipientsOfLastBroadcastAsync(fx);
        Assert.DoesNotContain(d.DisabledCandidateUserId, recipients);
        Assert.DoesNotContain(adminId, recipients);
        Assert.Contains(d.CandidateUserId, recipients);

        var feed = await new CandidateService(fx.Db, new hotjob.Services.Notifications.NotificationInboxService(fx.Services.GetRequiredService<IServiceScopeFactory>(), new RecordingBroadcaster())).GetMyNotificationsAsync(d.OwnerUserId, 1, 20);
        var item = Assert.Single(feed.Data!.Items);
        Assert.Equal(("Maintenance tonight", "HotJob is offline 22:00-23:00."), (item.Title, item.Content));

        var log = await fx.Db.AdminAuditLogs.AsNoTracking().SingleAsync();
        Assert.Equal(AuditActions.NotificationBroadcast, log.Action);
        Assert.Equal(AuditTargetTypes.NotificationBroadcast, log.TargetType);
        Assert.Contains("Audience=All", log.Detail);
        Assert.Contains("Recipients=4", log.Detail);
    }

    [Fact]
    public async Task Broadcast_ToCompany_AndRepeatedSendsAreAllowed()
    {
        await using var fx = await TestFixture.CreateAsync();
        await SignInAdminAsync(fx);
        var d = await SeedDirectoryAsync(fx);
        var service = BroadcastService(fx);
        CreateBroadcastRequest LocalRequest() => new()
        {
            RequestId = Guid.NewGuid(),
            Audience = "Company",
            CompanyId = d.CompanyId,
            Title = "Hi",
            Content = "Hello"
        };

        Assert.True((await service.SendAsync(LocalRequest())).Success);
        Assert.True((await service.SendAsync(LocalRequest())).Success);

        var recipients = await RecipientsOfLastBroadcastAsync(fx);
        Assert.Equal([d.OwnerUserId, d.OwnerUserId], recipients);
        var logs = await fx.Db.AdminAuditLogs.AsNoTracking().OrderBy(log => log.Id).ToListAsync();
        Assert.Equal(2, logs.Count);
        Assert.All(logs, log => Assert.Contains($"Audience=Company:{d.CompanyId}", log.Detail));
    }

    [Fact]
    public async Task Broadcast_BatchesLargeAudiences()
    {
        await using var fx = await TestFixture.CreateAsync();
        await SignInAdminAsync(fx);
        var role = await fx.Db.Roles.SingleOrDefaultAsync(r => r.Name == AppRoles.Candidate);
        if (role is null)
        {
            await fx.RoleManager.CreateAsync(new Microsoft.AspNetCore.Identity.IdentityRole(AppRoles.Candidate));
            role = await fx.Db.Roles.SingleAsync(r => r.Name == AppRoles.Candidate);
        }

        const int count = 537; // crosses the service's 500-recipient fan-out batch
        for (var i = 0; i < count; i++)
        {
            var id = $"bulk-{i:D4}";
            fx.Db.Users.Add(new ApplicationUser { Id = id, UserName = $"{id}@example.com", Email = $"{id}@example.com", IsActive = true });
            fx.Db.UserRoles.Add(new Microsoft.AspNetCore.Identity.IdentityUserRole<string> { UserId = id, RoleId = role.Id });
        }

        await fx.Db.SaveChangesAsync();
        fx.Db.ChangeTracker.Clear();

        var result = await BroadcastService(fx).SendAsync(new CreateBroadcastRequest
        {
            RequestId = Guid.NewGuid(),
            Audience = "Candidate",
            Title = "Hi",
            Content = "Hello"
        });

        Assert.Equal(count, result.Data!.RecipientCount);
        Assert.Equal(count, await fx.Db.Notifications.CountAsync(n => n.Kind == NotificationKinds.AdminBroadcast));
    }

    [Fact]
    public async Task Broadcast_Validation()
    {
        await using var fx = await TestFixture.CreateAsync();
        await SignInAdminAsync(fx);
        var d = await SeedDirectoryAsync(fx);
        var service = BroadcastService(fx);

        CreateBroadcastRequest Request(string title, string content, string audience = "All", int? companyId = null) =>
            new() { RequestId = Guid.NewGuid(), Title = title, Content = content, Audience = audience, CompanyId = companyId };

        Assert.Equal(ServiceErrorType.Validation, (await service.SendAsync(Request(" ", "x"))).ErrorType);
        Assert.Equal(ServiceErrorType.Validation, (await service.SendAsync(Request(new string('x', 201), "x"))).ErrorType);
        Assert.Equal(ServiceErrorType.Validation, (await service.SendAsync(Request("x", new string('x', 2001)))).ErrorType);
        Assert.Equal(ServiceErrorType.Validation, (await service.SendAsync(Request("x", "x", "Company"))).ErrorType);
        Assert.Equal(ServiceErrorType.NotFound, (await service.SendAsync(Request("x", "x", "Company", 9999))).ErrorType);

        // A company whose only member is pending has nobody to notify.
        var empty = await MatchTestData.CreateCompanyAsync(fx);
        Assert.Equal(ServiceErrorType.Validation, (await service.SendAsync(Request("x", "x", "Company", empty.Id))).ErrorType);

        Assert.Empty(await fx.Db.Notifications.ToListAsync());
        Assert.Empty(await fx.Db.AdminAuditLogs.ToListAsync());
    }

    [Fact]
    public async Task Broadcast_WithoutSignedInAdmin_ReturnsUnauthorized()
    {
        await using var fx = await TestFixture.CreateAsync();
        await SeedDirectoryAsync(fx);

        var result = await BroadcastService(fx).SendAsync(new CreateBroadcastRequest
        {
            RequestId = Guid.NewGuid(),
            Title = "x",
            Content = "x"
        });

        Assert.Equal(ServiceErrorType.Unauthorized, result.ErrorType);
        Assert.Empty(await fx.Db.Notifications.ToListAsync());
    }
}
