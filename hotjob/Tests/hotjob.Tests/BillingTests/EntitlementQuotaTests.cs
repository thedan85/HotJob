using System.Data.Common;
using hotjob.Data;
using hotjob.DTOs.Job;
using hotjob.Models;
using hotjob.Models.Billing;
using hotjob.Models.Job;
using hotjob.Models.Users;
using hotjob.Repositories.Job;
using hotjob.Services.Billing;
using hotjob.Services.Common;
using hotjob.Services.Job;
using hotjob.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;

namespace hotjob.Tests.BillingTests;

/// <summary>Effective-plan resolution, job quota enforcement and featured ordering (contract D6/D7).</summary>
public sealed class EntitlementQuotaTests
{
    private static JobService CreateService(TestFixture fx) => new(
        fx.Db,
        new JobPostingRepository(fx.Db),
        new EntitlementService(fx.Db, TimeProvider.System),
        new StubJobAlertService(),
        NullLogger<JobService>.Instance, TimeProvider.System);

    private static EntitlementService Entitlements(TestFixture fx) =>
        new(fx.Db, TimeProvider.System);

    private static async Task<(string UserId, int SkillId, int CategoryId, CompanyProfile Company)>
        SeedEmployerAsync(TestFixture fx)
    {
        var user = await fx.SeedUserAsync("owner@example.com", "Str0ng!Pass1", AppRoles.Employer);
        var company = new CompanyProfile
        {
            CompanyName = $"Co {Guid.NewGuid():N}",
            Status = CompanyStatus.Approved
        };
        fx.Db.CompanyProfiles.Add(company);
        var skill = new Skill { Name = $"C# {Guid.NewGuid():N}", Category = "Backend" };
        var category = new JobCategory { Name = $"Backend {Guid.NewGuid():N}" };
        fx.Db.Skills.Add(skill);
        fx.Db.JobCategories.Add(category);
        await fx.Db.SaveChangesAsync();
        fx.Db.Employers.Add(new Employer
        {
            UserId = user.Id,
            CompanyProfileId = company.Id,
            FullName = "Owner",
            IsOwner = true,
            MembershipStatus = MembershipStatus.Active
        });
        await fx.Db.SaveChangesAsync();
        return (user.Id, skill.Id, category.Id, company);
    }

    private static CreateJobRequest NewRequest(int skillId, int categoryId, JobStatus status = JobStatus.Published) => new()
    {
        Title = "Senior .NET Developer",
        Description = "Build things.",
        SalaryMin = 1000,
        SalaryMax = 2000,
        ExperienceRequired = 3,
        JobType = JobType.FullTime,
        Status = status,
        Skills = [new() { SkillId = skillId, ImportanceWeight = 7 }],
        CategoryIds = [categoryId]
    };

    private static UpdateJobRequest UpdateRequest(int skillId, int categoryId, JobStatus status) => new()
    {
        Title = "Senior .NET Developer",
        Description = "Build things.",
        SalaryMin = 1000,
        SalaryMax = 2000,
        ExperienceRequired = 3,
        JobType = JobType.FullTime,
        Status = status,
        Skills = [new() { SkillId = skillId, ImportanceWeight = 7 }],
        CategoryIds = [categoryId]
    };

    private static async Task AssignPlanAsync(TestFixture fx, int companyId, string code, DateTime? expiresAt)
    {
        var plan = await fx.Db.Plans.AsNoTracking().SingleAsync(p => p.Code == code);
        var company = await fx.Db.CompanyProfiles.SingleAsync(c => c.Id == companyId);
        company.PlanId = plan.Id;
        company.PlanStartedAt = DateTime.UtcNow;
        company.PlanExpiresAt = expiresAt;
        await fx.Db.SaveChangesAsync();
    }

    [Fact]
    public async Task FreePlan_BlocksSecondActiveJob_AndClosingFreesASlot()
    {
        await using var fx = await TestFixture.CreateAsync();
        await DatabaseSeeder.SeedAsync(fx.Db, NullLogger.Instance);
        var (userId, skillId, categoryId, _) = await SeedEmployerAsync(fx);
        var svc = CreateService(fx);

        var first = await svc.CreateAsync(userId, NewRequest(skillId, categoryId));
        Assert.True(first.Success, string.Join("; ", first.Errors));

        var blocked = await svc.CreateAsync(userId, NewRequest(skillId, categoryId));
        Assert.False(blocked.Success);
        Assert.Equal(ServiceErrorType.Conflict, blocked.ErrorType);
        Assert.Equal(
            "You have used all 1/1 job slots on your plan. Upgrade to post more.",
            blocked.Errors.Single());

        await svc.DeleteOrCloseAsync(userId, first.Data!.Id);
        var afterClose = await svc.CreateAsync(userId, NewRequest(skillId, categoryId));
        Assert.True(afterClose.Success, string.Join("; ", afterClose.Errors));
    }

    [Fact]
    public async Task DraftJobs_CountTowardsQuota()
    {
        await using var fx = await TestFixture.CreateAsync();
        await DatabaseSeeder.SeedAsync(fx.Db, NullLogger.Instance);
        var (userId, skillId, categoryId, _) = await SeedEmployerAsync(fx);
        var svc = CreateService(fx);

        var draft = await svc.CreateAsync(userId, NewRequest(skillId, categoryId, JobStatus.Draft));
        var second = await svc.CreateAsync(userId, NewRequest(skillId, categoryId, JobStatus.Draft));

        Assert.True(draft.Success);
        Assert.False(second.Success);
        Assert.Equal(ServiceErrorType.Conflict, second.ErrorType);
    }

    [Fact]
    public async Task ExpiredPaidPlan_FallsBackToFreeQuota()
    {
        await using var fx = await TestFixture.CreateAsync();
        await DatabaseSeeder.SeedAsync(fx.Db, NullLogger.Instance);
        var (userId, skillId, categoryId, company) = await SeedEmployerAsync(fx);
        await AssignPlanAsync(fx, company.Id, Plan.GrowthCode, DateTime.UtcNow.AddDays(-1));
        var svc = CreateService(fx);

        var entitlement = await Entitlements(fx).GetForUserAsync(userId);
        Assert.NotNull(entitlement);
        Assert.True(entitlement!.IsFree);
        Assert.Equal(1, entitlement.JobQuota);

        Assert.True((await svc.CreateAsync(userId, NewRequest(skillId, categoryId))).Success);
        var second = await svc.CreateAsync(userId, NewRequest(skillId, categoryId));
        Assert.Equal(ServiceErrorType.Conflict, second.ErrorType);
    }

    [Fact]
    public async Task PaidPlan_UsesItsQuota()
    {
        await using var fx = await TestFixture.CreateAsync();
        await DatabaseSeeder.SeedAsync(fx.Db, NullLogger.Instance);
        var (userId, skillId, categoryId, company) = await SeedEmployerAsync(fx);
        await AssignPlanAsync(fx, company.Id, Plan.StarterCode, DateTime.UtcNow.AddDays(30));
        var svc = CreateService(fx);

        for (var index = 0; index < 5; index++)
        {
            var created = await svc.CreateAsync(userId, NewRequest(skillId, categoryId));
            Assert.True(created.Success, string.Join("; ", created.Errors));
        }

        var blocked = await svc.CreateAsync(userId, NewRequest(skillId, categoryId));
        Assert.Equal(ServiceErrorType.Conflict, blocked.ErrorType);
        Assert.Contains("5/5 job slots", blocked.Errors.Single());
    }

    [Fact]
    public async Task PaidPlanQuota_SnapshotTiedToGrantingPayment_RenewalRefundRevokeFallbacks()
    {
        await using var fx = await TestFixture.CreateAsync();
        await DatabaseSeeder.SeedAsync(fx.Db, NullLogger.Instance);
        var (userId, _, _, company) = await SeedEmployerAsync(fx);
        var starter = await fx.Db.Plans.SingleAsync(p => p.Code == Plan.StarterCode);
        starter.JobQuota = 3;
        var t0 = DateTime.UtcNow;
        company.PlanId = starter.Id;
        company.PlanStartedAt = t0;
        company.PlanExpiresAt = t0.AddDays(60);
        await fx.Db.SaveChangesAsync();

        Payment NewPaidPayment(string txnRef, DateTime paidAt, int snapshot) => new()
        {
            PayerUserId = userId,
            CompanyProfileId = company.Id,
            PlanId = starter.Id,
            Purpose = PaymentPurpose.EmployerPlan,
            Amount = 500_000,
            DurationDaysSnapshot = 30,
            JobQuotaSnapshot = snapshot,
            Status = PaymentStatus.Paid,
            CreatedAt = paidAt,
            PaidAt = paidAt,
            VnpTxnRef = txnRef
        };

        fx.Db.Payments.AddRange(
            NewPaidPayment("HJQUOTA001", t0, 5),
            NewPaidPayment("HJQUOTA002", t0.AddDays(1), 2));
        await fx.Db.SaveChangesAsync();
        fx.Db.ChangeTracker.Clear();

        async Task<int> QuotaAsync() => (await Entitlements(fx).GetForUserAsync(userId))!.JobQuota;

        // A stacked future renewal (snapshot 2) must not change the current period's quota (5),
        // and neither must the live catalogue quota (3).
        Assert.Equal(5, await QuotaAsync());

        // Granting payment refunded -> live fallback (3); the renewal snapshot stays ignored.
        var granting = await fx.Db.Payments.SingleAsync(p => p.VnpTxnRef == "HJQUOTA001");
        granting.Status = PaymentStatus.Refunded;
        await fx.Db.SaveChangesAsync();
        fx.Db.ChangeTracker.Clear();
        Assert.Equal(3, await QuotaAsync());

        // Granting payment paid again, renewal manual grant revoked -> granting snapshot applies.
        granting = await fx.Db.Payments.SingleAsync(p => p.VnpTxnRef == "HJQUOTA001");
        granting.Status = PaymentStatus.Paid;
        var renewal = await fx.Db.Payments.SingleAsync(p => p.VnpTxnRef == "HJQUOTA002");
        renewal.Status = PaymentStatus.Revoked;
        await fx.Db.SaveChangesAsync();
        fx.Db.ChangeTracker.Clear();
        Assert.Equal(5, await QuotaAsync());

        // A new period starting at the renewal payment takes that payment's snapshot (2).
        renewal = await fx.Db.Payments.SingleAsync(p => p.VnpTxnRef == "HJQUOTA002");
        renewal.Status = PaymentStatus.Paid;
        company = await fx.Db.CompanyProfiles.SingleAsync(c => c.Id == company.Id);
        company.PlanStartedAt = t0.AddDays(1);
        await fx.Db.SaveChangesAsync();
        fx.Db.ChangeTracker.Clear();
        Assert.Equal(2, await QuotaAsync());
    }

    [Fact]
    public async Task ReopeningAJob_IsBlockedWhenQuotaIsFull()
    {
        await using var fx = await TestFixture.CreateAsync();
        await DatabaseSeeder.SeedAsync(fx.Db, NullLogger.Instance);
        var (userId, skillId, categoryId, _) = await SeedEmployerAsync(fx);
        var svc = CreateService(fx);

        var closedJob = await svc.CreateAsync(userId, NewRequest(skillId, categoryId));
        await svc.DeleteOrCloseAsync(userId, closedJob.Data!.Id);
        var activeJob = await svc.CreateAsync(userId, NewRequest(skillId, categoryId));
        Assert.True(activeJob.Success);

        var reopen = await svc.UpdateAsync(
            userId, closedJob.Data.Id, UpdateRequest(skillId, categoryId, JobStatus.Published));
        Assert.False(reopen.Success);
        Assert.Equal(ServiceErrorType.Conflict, reopen.ErrorType);

        await svc.DeleteOrCloseAsync(userId, activeJob.Data!.Id);
        var reopened = await svc.UpdateAsync(
            userId, closedJob.Data.Id, UpdateRequest(skillId, categoryId, JobStatus.Published));
        Assert.True(reopened.Success, string.Join("; ", reopened.Errors));
        Assert.Equal(JobStatus.PendingApproval, reopened.Data!.Status);
    }

    [Theory]
    [InlineData(JobStatus.PendingApproval)]
    [InlineData(JobStatus.Approved)]
    public async Task JobsInTheApprovalPipeline_HoldAQuotaSlot(JobStatus pipelineStatus)
    {
        await using var fx = await TestFixture.CreateAsync();
        await DatabaseSeeder.SeedAsync(fx.Db, NullLogger.Instance);
        var (userId, skillId, categoryId, _) = await SeedEmployerAsync(fx);
        var svc = CreateService(fx);

        var first = await svc.CreateAsync(userId, NewRequest(skillId, categoryId));
        Assert.True(first.Success, string.Join("; ", first.Errors));
        Assert.Equal(JobStatus.PendingApproval, first.Data!.Status);
        if (pipelineStatus == JobStatus.Approved)
        {
            await fx.ApproveJobAsync(first.Data.Id);
        }

        var blocked = await svc.CreateAsync(userId, NewRequest(skillId, categoryId));

        Assert.False(blocked.Success);
        Assert.Equal(ServiceErrorType.Conflict, blocked.ErrorType);
    }

    [Fact]
    public async Task RejectedJob_FreesItsQuotaSlot_AndResubmittingNeedsOneAgain()
    {
        await using var fx = await TestFixture.CreateAsync();
        await DatabaseSeeder.SeedAsync(fx.Db, NullLogger.Instance);
        var (userId, skillId, categoryId, _) = await SeedEmployerAsync(fx);
        var svc = CreateService(fx);

        var first = await svc.CreateAsync(userId, NewRequest(skillId, categoryId));
        await fx.RejectJobAsync(first.Data!.Id);
        var second = await svc.CreateAsync(userId, NewRequest(skillId, categoryId));

        Assert.True(second.Success, string.Join("; ", second.Errors));

        var resubmit = await svc.UpdateAsync(
            userId, first.Data.Id, UpdateRequest(skillId, categoryId, JobStatus.Published));
        Assert.False(resubmit.Success);
        Assert.Equal(ServiceErrorType.Conflict, resubmit.ErrorType);
    }

    [Fact]
    public async Task Entitlement_ReportsUsageAndRemainingSlots()
    {
        await using var fx = await TestFixture.CreateAsync();
        await DatabaseSeeder.SeedAsync(fx.Db, NullLogger.Instance);
        var (userId, skillId, categoryId, _) = await SeedEmployerAsync(fx);
        await CreateService(fx).CreateAsync(userId, NewRequest(skillId, categoryId));

        var entitlement = await Entitlements(fx).GetForUserAsync(userId);

        Assert.NotNull(entitlement);
        Assert.Equal(1, entitlement!.ActiveJobCount);
        Assert.Equal(0, entitlement.RemainingSlots);
        Assert.True(entitlement.CanAddJob is false);
        Assert.True(entitlement.IsOwner);
        Assert.Equal(Plan.FreeCode, entitlement.PlanCode);
    }

    [Fact]
    public async Task FeaturedPublishedJobs_SortBeforeNewestJobs()
    {
        await using var fx = await TestFixture.CreateAsync();
        await DatabaseSeeder.SeedAsync(fx.Db, NullLogger.Instance);
        var (_, _, _, company) = await SeedEmployerAsync(fx);
        var now = DateTime.UtcNow;

        var olderFeatured = new JobPosting
        {
            CompanyProfileId = company.Id,
            Title = "Featured",
            Description = "Build",
            Status = JobStatus.Published,
            CreatedAt = now.AddDays(-10),
            FeaturedUntil = now.AddDays(2)
        };
        var newerPlain = new JobPosting
        {
            CompanyProfileId = company.Id,
            Title = "Plain",
            Description = "Build",
            Status = JobStatus.Published,
            CreatedAt = now
        };
        fx.Db.JobPostings.AddRange(olderFeatured, newerPlain);
        await fx.Db.SaveChangesAsync();

        var (items, total) = await new JobPostingRepository(fx.Db)
            .BrowsePublishedAsync(null, null, null, null, null, null, null, null, 1, 20);

        Assert.Equal(2, total);
        Assert.Equal("Featured", items[0].Title);
        Assert.Equal("Plain", items[1].Title);
    }

    [Fact]
    public async Task CreateAsync_TooManyCategoriesAndSkills_ReturnsValidation()
    {
        await using var fx = await TestFixture.CreateAsync();
        await DatabaseSeeder.SeedAsync(fx.Db, NullLogger.Instance);
        var (userId, skillId, categoryId, _) = await SeedEmployerAsync(fx);
        var svc = CreateService(fx);

        var manyCategories = NewRequest(skillId, categoryId, JobStatus.Draft);
        manyCategories.CategoryIds = Enumerable.Range(1, 101).ToList();
        var categoryResult = await svc.CreateAsync(userId, manyCategories);
        Assert.False(categoryResult.Success);
        Assert.Equal(ServiceErrorType.Validation, categoryResult.ErrorType);
        Assert.Contains(categoryResult.Errors, e => e.Contains("100 categories"));

        var manySkills = NewRequest(skillId, categoryId, JobStatus.Draft);
        manySkills.Skills = Enumerable.Range(1, 101).Select(id => new JobSkillInput { SkillId = id, ImportanceWeight = 5 }).ToList();
        var skillResult = await svc.CreateAsync(userId, manySkills);
        Assert.False(skillResult.Success);
        Assert.Equal(ServiceErrorType.Validation, skillResult.ErrorType);
        Assert.Contains(skillResult.Errors, e => e.Contains("100 skills"));
    }

    [Fact]
    public async Task CreateAsync_UnspecifiedExpiry_StoredAsEndOfVietnamDay()
    {
        await using var fx = await TestFixture.CreateAsync();
        await DatabaseSeeder.SeedAsync(fx.Db, NullLogger.Instance);
        var (userId, skillId, categoryId, _) = await SeedEmployerAsync(fx);
        var svc = CreateService(fx);
        var picked = DateTime.SpecifyKind(DateTime.UtcNow.Date.AddDays(7), DateTimeKind.Unspecified);
        var request = NewRequest(skillId, categoryId, JobStatus.Draft);
        request.ExpiryDate = picked;

        var created = await svc.CreateAsync(userId, request);

        Assert.True(created.Success, string.Join("; ", created.Errors));
        var stored = fx.Db.JobPostings.AsNoTracking().Single(j => j.Id == created.Data!.Id);
        Assert.Equal(VietnamTime.FromVietnam(picked.Date.AddDays(1)), stored.ExpiryDate);
    }

    [Fact]
    public async Task ParallelCreates_FreeQuotaOne_ExactlyOneSucceeds()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"hotjob-quota-{Guid.NewGuid():N}.db");
        var connectionString = $"Data Source={dbPath}";
        try
        {
            string userId;
            int skillId;
            int categoryId;
            await using (var fx1 = await TestFixture.CreateAsync(sqliteConnectionString: connectionString))
            {
                await DatabaseSeeder.SeedAsync(fx1.Db, NullLogger.Instance);
                (userId, skillId, categoryId, _) = await SeedEmployerAsync(fx1);
                await using var fx2 = await TestFixture.CreateAsync(sqliteConnectionString: connectionString);

                var results = await Task.WhenAll(
                    CreateService(fx1).CreateAsync(userId, NewRequest(skillId, categoryId)),
                    CreateService(fx2).CreateAsync(userId, NewRequest(skillId, categoryId)));

                Assert.Single(results, r => r.Success);
                Assert.Single(results, r => !r.Success && r.ErrorType == ServiceErrorType.Conflict);
                Assert.Equal(1, await fx1.Db.JobPostings.AsNoTracking().CountAsync());
            }
        }
        finally
        {
            foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
            {
                try { File.Delete(dbPath + suffix); } catch { /* best-effort temp cleanup */ }
            }
        }
    }

    [Fact]
    public async Task ParallelReopens_FreeQuotaOne_ExactlyOneSucceeds()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"hotjob-reopen-{Guid.NewGuid():N}.db");
        var connectionString = $"Data Source={dbPath}";
        try
        {
            string userId;
            int skillId;
            int categoryId;
            await using (var fx1 = await TestFixture.CreateAsync(sqliteConnectionString: connectionString))
            {
                await DatabaseSeeder.SeedAsync(fx1.Db, NullLogger.Instance);
                (userId, skillId, categoryId, _) = await SeedEmployerAsync(fx1);
                var svc1 = CreateService(fx1);
                var first = await svc1.CreateAsync(userId, NewRequest(skillId, categoryId));
                Assert.True(first.Success, string.Join("; ", first.Errors));
                Assert.True((await svc1.DeleteOrCloseAsync(userId, first.Data!.Id)).Success);
                var second = await svc1.CreateAsync(userId, NewRequest(skillId, categoryId));
                Assert.True(second.Success, string.Join("; ", second.Errors));
                Assert.True((await svc1.DeleteOrCloseAsync(userId, second.Data!.Id)).Success);

                await using var fx2 = await TestFixture.CreateAsync(sqliteConnectionString: connectionString);
                var svc2 = CreateService(fx2);

                var results = await Task.WhenAll(
                    svc1.UpdateAsync(userId, first.Data.Id, UpdateRequest(skillId, categoryId, JobStatus.Published)),
                    svc2.UpdateAsync(userId, second.Data.Id, UpdateRequest(skillId, categoryId, JobStatus.Published)));

                Assert.Single(results, r => r.Success);
                Assert.Single(results, r => !r.Success && r.ErrorType == ServiceErrorType.Conflict);
                Assert.Equal(1, await fx1.Db.JobPostings.AsNoTracking().CountAsync(job =>
                    job.Status == JobStatus.Draft || job.Status == JobStatus.PendingApproval
                    || job.Status == JobStatus.Approved || job.Status == JobStatus.Published));
            }
        }
        finally
        {
            foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
            {
                try { File.Delete(dbPath + suffix); } catch { /* best-effort temp cleanup */ }
            }
        }
    }

    [Fact]
    public async Task CreateAsync_RaceLossThenUnrelatedSave_DoesNotFlushPhantomJob()
    {
        await using var fx = await TestFixture.CreateAsync();
        await DatabaseSeeder.SeedAsync(fx.Db, NullLogger.Instance);
        var (userId, skillId, categoryId, _) = await SeedEmployerAsync(fx);
        fx.Db.ChangeTracker.Clear();

        // One-shot interceptor: the first JobPostings insert loses the quota race.
        var interceptor = new FailFirstJobInsertInterceptor();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(fx.Connection)
            .AddInterceptors(interceptor)
            .Options;
        await using var db = new ApplicationDbContext(options);
        var svc = new JobService(
            db,
            new JobPostingRepository(db),
            new EntitlementService(db, TimeProvider.System),
            new StubJobAlertService(),
            NullLogger<JobService>.Instance,
            TimeProvider.System);

        var raced = await svc.CreateAsync(userId, NewRequest(skillId, categoryId, JobStatus.Draft));
        Assert.False(raced.Success);
        Assert.Equal(ServiceErrorType.Conflict, raced.ErrorType);

        // Same scoped context: an unrelated save must not flush the rolled-back job.
        db.Notifications.Add(new Notification
        {
            UserId = userId,
            Title = "Unrelated",
            Content = "Unrelated save.",
            Kind = "test",
            CreatedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync();

        fx.Db.ChangeTracker.Clear();
        Assert.Equal(0, await fx.Db.JobPostings.AsNoTracking().CountAsync());
        Assert.Equal(1, await fx.Db.Notifications.AsNoTracking().CountAsync());

        // Retry on the same context now succeeds exactly once.
        var retry = await svc.CreateAsync(userId, NewRequest(skillId, categoryId, JobStatus.Draft));
        Assert.True(retry.Success, string.Join("; ", retry.Errors));
        Assert.Equal(1, await fx.Db.JobPostings.AsNoTracking().CountAsync());
    }

    private sealed class FailFirstJobInsertInterceptor : DbCommandInterceptor
    {
        private bool _failed;

        // EF SQLite inserts run through the reader path (RETURNING), not NonQuery.
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (!_failed
                && command.CommandText.Contains("INSERT", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains("JobPostings", StringComparison.OrdinalIgnoreCase))
            {
                _failed = true;
                throw new DbUpdateException("database is locked", new Exception("database is locked"));
            }

            return ValueTask.FromResult(result);
        }
    }
}
