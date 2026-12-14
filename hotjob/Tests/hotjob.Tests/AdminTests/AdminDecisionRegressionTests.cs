using System.Text.Json;
using hotjob.Data;
using hotjob.DTOs.Employer;
using hotjob.Models;
using hotjob.Models.Admin;
using hotjob.Models.Application;
using hotjob.Models.Billing;
using hotjob.Models.Users;
using hotjob.Repositories.Employer;
using hotjob.Services.Admin;
using hotjob.Services.Billing;
using hotjob.Services.Candidate;
using hotjob.Services.Common;
using hotjob.Services.ML;
using hotjob.Tests.Support;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using EmployerCompanyService = hotjob.Services.Employer.CompanyService;
using EmployerNotificationService = hotjob.Services.Employer.NotificationService;

namespace hotjob.Tests.AdminTests;

/// <summary>
/// Regression tests from the admin logic review: each one pins a defect that was reproduced and fixed
/// (admin decisions undone by another path, erased accounts brought back, stale toggles, and so on).
/// </summary>
public sealed class AdminDecisionRegressionTests
{
    private const string AdminEmail = "regression-admin@example.com";

    private sealed class NoopStorage : ICvFileStorage
    {
        public Task<ServiceResult<string>> SaveAsync(int candidateId, string? fileName, long length, Stream content, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<bool> DeleteAsync(string? relativeUrl, CancellationToken cancellationToken = default) => Task.FromResult(true);

        public bool TryResolvePath(string? relativeUrl, out string fullPath) { fullPath = string.Empty; return false; }
    }

    private static async Task<string> SignInAdminAsync(TestFixture fx)
    {
        var admin = await fx.SeedUserAsync(AdminEmail, role: AppRoles.Admin);
        fx.SignInAdminOnCircuit(admin.Id, AdminEmail);
        return admin.Id;
    }

    private static AdminPrivacyService Privacy(TestFixture fx) =>
        new(fx.Db, fx.CreateAuditService(), new NoopStorage(), NullLogger<AdminPrivacyService>.Instance);

    private static AdminUserService Users(TestFixture fx) =>
        new(fx.Db, fx.UserManager, fx.CreateAuditService(), NullLogger<AdminUserService>.Instance);

    // ------------------------------------------------------------------ company and membership decisions

    [Fact]
    public async Task ApproveCompany_DoesNotLiftASuspension()
    {
        await using var fx = await TestFixture.CreateAsync();
        var adminId = await SignInAdminAsync(fx);
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var owner = await MatchTestData.CreateEmployerAsync(fx, company.Id, "owner@example.com");
        var service = fx.CreateCompanyAdminService();

        Assert.True((await service.DeactivateAsync(company.Id, adminId, "Scam reports")).Success);
        Assert.True((await service.RejectAsync(company.Id, adminId, "No business license")).Success);
        Assert.True((await service.ApproveAsync(company.Id, adminId)).Success);

        var stored = await fx.Db.CompanyProfiles.AsNoTracking().SingleAsync(c => c.Id == company.Id);
        Assert.Equal(CompanyStatus.Approved, stored.Status);
        Assert.False(stored.IsActive);
        Assert.False(await fx.Db.AdminAuditLogs.AnyAsync(log => log.Action == AuditActions.CompanyReactivate));
        var approved = await fx.Db.Notifications.AsNoTracking()
            .SingleAsync(n => n.UserId == owner.UserId && n.Title == $"Company '{company.CompanyName}' approved");
        Assert.Contains("still suspended", approved.Content);
    }

    [Fact]
    public async Task ApproveMembership_DoesNotLiftADeactivation()
    {
        await using var fx = await TestFixture.CreateAsync();
        var adminId = await SignInAdminAsync(fx);
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var member = await MatchTestData.CreateEmployerAsync(fx, company.Id, "joiner@example.com");
        member.IsOwner = false;
        member.MembershipStatus = MembershipStatus.Pending;
        member.IsActive = false;
        await fx.Db.SaveChangesAsync();

        // L39: approving a deactivated member is refused; the membership stays Pending.
        var result = await fx.CreateEmployerAdminService().ApproveAsync(member.Id, adminId);
        Assert.False(result.Success);
        Assert.Equal(ServiceErrorType.Conflict, result.ErrorType);

        var stored = await fx.Db.Employers.AsNoTracking().SingleAsync(e => e.Id == member.Id);
        Assert.Equal(MembershipStatus.Pending, stored.MembershipStatus);
        Assert.False(stored.IsActive);
    }

    [Fact]
    public async Task ReactivateRejectedMembership_IsRefused_AndKeepsTheReason()
    {
        await using var fx = await TestFixture.CreateAsync();
        var adminId = await SignInAdminAsync(fx);
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var user = await fx.SeedUserAsync("join@example.com", "Str0ng!Pass1", AppRoles.Employer);
        var member = new Employer { UserId = user.Id, CompanyProfileId = company.Id, FullName = "Joiner", MembershipStatus = MembershipStatus.Pending };
        fx.Db.Employers.Add(member);
        await fx.Db.SaveChangesAsync();
        var service = fx.CreateEmployerAdminService();
        Assert.True((await service.RejectAsync(member.Id, adminId, "Not an employee")).Success);

        var reactivated = await service.ReactivateAsync(member.Id, adminId);

        Assert.Equal(ServiceErrorType.Conflict, reactivated.ErrorType);
        fx.Db.ChangeTracker.Clear();
        var stored = await fx.Db.Employers.AsNoTracking().SingleAsync(e => e.Id == member.Id);
        Assert.Equal(MembershipStatus.Rejected, stored.MembershipStatus);
        Assert.False(stored.IsActive);
        Assert.NotNull(stored.DeactivationReason);
    }

    [Theory]
    [InlineData("deactivated-owner")]
    [InlineData("suspended-company")]
    [InlineData("rejected-company")]
    public async Task OwnerBlockedByAnAdmin_CannotApproveJoinRequests(string scenario)
    {
        await using var fx = await TestFixture.CreateAsync();
        var company = new CompanyProfile
        {
            CompanyName = $"Blocked {scenario}",
            Status = scenario == "rejected-company" ? CompanyStatus.Rejected : CompanyStatus.Approved,
            IsActive = scenario != "suspended-company"
        };
        fx.Db.CompanyProfiles.Add(company);
        await fx.Db.SaveChangesAsync();
        var ownerUser = await fx.SeedUserAsync("owner11@example.com", "Str0ng!Pass1", AppRoles.Employer);
        fx.Db.Employers.Add(new Employer
        {
            UserId = ownerUser.Id, CompanyProfileId = company.Id, FullName = "Owner", IsOwner = true,
            MembershipStatus = MembershipStatus.Active, IsActive = scenario != "deactivated-owner"
        });
        var joinerUser = await fx.SeedUserAsync("joiner11@example.com", "Str0ng!Pass1", AppRoles.Employer);
        var joiner = new Employer { UserId = joinerUser.Id, CompanyProfileId = company.Id, FullName = "Joiner", MembershipStatus = MembershipStatus.Pending };
        fx.Db.Employers.Add(joiner);
        await fx.Db.SaveChangesAsync();
        var companies = new EmployerCompanyService(fx.Db, NullLogger<EmployerCompanyService>.Instance, TimeProvider.System);

        var approved = await companies.ApproveMemberAsync(ownerUser.Id, joiner.Id);

        Assert.False(approved.Success);
        Assert.Equal(MembershipStatus.Pending, (await fx.Db.Employers.AsNoTracking().SingleAsync(e => e.Id == joiner.Id)).MembershipStatus);
        if (scenario == "rejected-company")
        {
            // A rejected company may still turn requests down; it just cannot grow its team.
            Assert.True((await companies.RejectMemberAsync(ownerUser.Id, joiner.Id)).Success);
        }
    }

    // ------------------------------------------------------------------ billing

    private static BillingService Billing(TestFixture fx)
    {
        var vnPay = new VnPayService(Options.Create(new VnPayOptions
        {
            TmnCode = "TESTCODE",
            HashSecret = "secret",
            BaseUrl = "https://sandbox.vnpayment.vn/paymentv2/vpcpay.html",
            ReturnUrl = "https://localhost/api/vnpay/return"
        }));
        return new BillingService(fx.Db, vnPay, Options.Create(new BillingOptions()), TimeProvider.System, NullLogger<BillingService>.Instance);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task SuspendedCompanyOrOwner_CannotStartACheckout(bool companyActive, bool ownerActive)
    {
        await using var fx = await TestFixture.CreateAsync();
        await DatabaseSeeder.SeedAsync(fx.Db, NullLogger.Instance);
        var company = await MatchTestData.CreateCompanyAsync(fx);
        company.IsActive = companyActive;
        var owner = await MatchTestData.CreateEmployerAsync(fx, company.Id, "payer@example.com");
        owner.IsActive = ownerActive;
        await fx.Db.SaveChangesAsync();
        var job = await MatchTestData.CreateJobAsync(fx, company.Id, []);
        var billing = Billing(fx);

        var plan = await billing.CreateEmployerPlanCheckoutAsync(owner.UserId, Plan.StarterCode, "203.0.113.7");
        var featured = await billing.CreateFeaturedCheckoutAsync(owner.UserId, job.Id, "203.0.113.7");

        if (companyActive && ownerActive)
        {
            Assert.True(plan.Success, string.Join("; ", plan.Errors));
            return;
        }

        Assert.Equal(ServiceErrorType.Unauthorized, plan.ErrorType);
        Assert.Equal(ServiceErrorType.Unauthorized, featured.ErrorType);
        Assert.False(await fx.Db.Payments.AnyAsync());
    }

    // ------------------------------------------------------------------ erased accounts

    [Fact]
    public async Task ErasedAccount_CannotBeEnabled_OrGivenAPassword()
    {
        await using var fx = await TestFixture.CreateAsync();
        await SignInAdminAsync(fx);
        var (candidate, _) = await MatchTestData.CreateCandidateAsync(fx, "alice@example.com");
        Assert.True((await Privacy(fx).AnonymizeCandidateAsync(candidate.UserId, "Request #1", "alice@example.com")).Success);
        fx.Db.ChangeTracker.Clear();

        Assert.Equal(ServiceErrorType.Conflict, (await fx.CreateAdminService().SetUserActiveAsync(candidate.UserId, active: true)).ErrorType);
        Assert.Equal(ServiceErrorType.Conflict, (await Users(fx).ResetPasswordAsync(candidate.UserId)).ErrorType);

        fx.Db.ChangeTracker.Clear();
        var user = await fx.Db.Users.AsNoTracking().SingleAsync(u => u.Id == candidate.UserId);
        Assert.False(user.IsActive);
        Assert.Null(user.PasswordHash);
    }

    [Theory]
    [InlineData(MembershipStatus.Pending)]
    [InlineData(MembershipStatus.Rejected)]
    public async Task Erase_RemovesAnUnapprovedJoinRequest(MembershipStatus status)
    {
        await using var fx = await TestFixture.CreateAsync();
        var adminId = await SignInAdminAsync(fx);
        var (candidate, _) = await MatchTestData.CreateCandidateAsync(fx, "bob@example.com");
        var employerRole = new IdentityRole(AppRoles.Employer);
        Assert.True((await fx.RoleManager.CreateAsync(employerRole)).Succeeded);
        var bobUser = await fx.UserManager.FindByIdAsync(candidate.UserId);
        Assert.True((await fx.UserManager.AddToRoleAsync(bobUser!, AppRoles.Employer)).Succeeded);
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var request = new Employer
        {
            UserId = candidate.UserId, CompanyProfileId = company.Id, FullName = "Bob Tran",
            MembershipStatus = MembershipStatus.Pending
        };
        fx.Db.Employers.Add(request);
        await fx.Db.SaveChangesAsync();
        if (status == MembershipStatus.Rejected)
            Assert.True((await fx.CreateEmployerAdminService().RejectAsync(request.Id, adminId, "Bob Tran is not on staff")).Success);
        fx.Db.ChangeTracker.Clear();

        var result = await Privacy(fx).AnonymizeCandidateAsync(candidate.UserId, "Request #2", "bob@example.com");

        Assert.True(result.Success, string.Join("; ", result.Errors));
        fx.Db.ChangeTracker.Clear();
        Assert.False(await fx.Db.Employers.AnyAsync(e => e.UserId == candidate.UserId));
        Assert.False(await fx.Db.UserRoles.AnyAsync(ur => ur.UserId == candidate.UserId && ur.RoleId == employerRole.Id));
        var logs = await fx.Db.AdminAuditLogs.AsNoTracking().ToListAsync();
        Assert.All(logs, log => Assert.DoesNotContain("Bob Tran", log.Detail ?? string.Empty, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Erase_RemovesTheNameFromEmployersNewApplicationNotices()
    {
        await using var fx = await TestFixture.CreateAsync();
        await SignInAdminAsync(fx);
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var owner = await MatchTestData.CreateEmployerAsync(fx, company.Id, "hr@example.com");
        var job = await MatchTestData.CreateJobAsync(fx, company.Id, [], title: "Backend dev");
        var (alice, aliceCv) = await MatchTestData.CreateCandidateAsync(fx, "alice@example.com");
        alice.FullName = "Alice Nguyen";
        var (carol, carolCv) = await MatchTestData.CreateCandidateAsync(fx, "carol@example.com");
        carol.FullName = "Carol Le";
        await MatchTestData.CreateApplicationAsync(fx, job, aliceCv, alice, ApplicationStatus.Pending);
        await MatchTestData.CreateApplicationAsync(fx, job, carolCv, carol, ApplicationStatus.Pending);
        fx.Db.Notifications.AddRange(
            new Notification
            {
                UserId = owner.UserId, RelatedJobPostingId = job.Id, Title = "New application for Backend dev",
                Content = "Alice Nguyen applied for \"Backend dev\" with the resume \"Primary CV\"."
            },
            new Notification
            {
                // Written before notices carried a job id.
                UserId = owner.UserId, Title = "New application for Backend dev",
                Content = "Alice Nguyen applied for \"Backend dev\" with the resume \"Old CV\"."
            },
            new Notification
            {
                UserId = owner.UserId, RelatedJobPostingId = job.Id, Title = "New application for Backend dev",
                Content = "Carol Le applied for \"Backend dev\" with the resume \"Primary CV\"."
            });
        await fx.Db.SaveChangesAsync();
        fx.Db.ChangeTracker.Clear();

        Assert.True((await Privacy(fx).AnonymizeCandidateAsync(alice.UserId, "Request #3", "alice@example.com")).Success);

        fx.Db.ChangeTracker.Clear();
        var contents = await fx.Db.Notifications.AsNoTracking()
            .Where(n => n.UserId == owner.UserId)
            .OrderBy(n => n.Id)
            .Select(n => n.Content!)
            .ToListAsync();
        // Two scrubbed legacy notices, Carol's untouched notice, plus the fresh
        // withdrawal/erasure notice for Alice's just-withdrawn application.
        Assert.Equal(4, contents.Count);
        Assert.All(contents.Take(2), content =>
        {
            Assert.DoesNotContain("Alice", content);
            Assert.Contains("personal data has since been erased", content);
        });
        Assert.StartsWith("Carol Le applied", contents[2]);
        Assert.Contains("Backend dev", contents[3]);
        Assert.Contains("erased", contents[3], StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Alice", contents[3], StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Erasure deletes the CV skills, and training skips applications whose resume has none, so an
    /// erased candidate's outcomes (including the withdrawals erasure records) never reach the model.
    /// </summary>
    [Fact]
    public async Task ErasedCandidatesApplications_AreLeftOutOfMatchTraining()
    {
        await using var fx = await TestFixture.CreateAsync();
        var adminId = await SignInAdminAsync(fx);
        using var temp = new TempModelDirectory();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 1, 9, 0, 0, TimeSpan.Zero));
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var skill = await MatchTestData.GetOrCreateSkillAsync(fx, "C#");
        var (kept, keptCv) = await MatchTestData.CreateCandidateAsync(fx, "kept@example.com", ("C#", 3));
        var (erased, erasedCv) = await MatchTestData.CreateCandidateAsync(fx, "erased@example.com", ("C#", 3));
        for (var i = 0; i < 3; i++)
        {
            var job = await MatchTestData.CreateJobAsync(fx, company.Id, [(skill.Id, 10)], title: $"Role {i}");
            var keptApplication = await MatchTestData.CreateApplicationAsync(fx, job, keptCv, kept, ApplicationStatus.Offered);
            keptApplication.SnapshotJson = JsonSerializer.Serialize(new ResumeSnapshot(
                keptCv.Title, keptCv.Summary, keptCv.FileUrl, [], [], [new SnapshotSkill(skill.Id, "C#", 3)]));
            keptApplication.JobSnapshotJson = JsonSerializer.Serialize(
                new JobSnapshot(1, [new JobSnapshotSkill(skill.Id, 10, 0)]));
            await fx.Db.SaveChangesAsync();
            await MatchTestData.CreateApplicationAsync(fx, job, erasedCv, erased, ApplicationStatus.Rejected);
        }

        Assert.True((await Privacy(fx).AnonymizeCandidateAsync(erased.UserId, "Request #4", "erased@example.com")).Success);
        fx.Db.ChangeTracker.Clear();

        var service = new MatchScoreService(
            fx.Db,
            temp.CreateStore(),
            new CandidatePremiumService(fx.Db, clock),
            Options.Create(temp.CreateOptions(50)),
            clock,
            NullLogger<MatchScoreService>.Instance);
        var result = await service.TrainAsync(adminId);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal(3, result.Data!.RecordCount);
    }

    // ------------------------------------------------------------------ account enable / disable

    [Fact]
    public async Task SetUserActive_ToTheCurrentState_IsAConflict_NotAFlip()
    {
        await using var fx = await TestFixture.CreateAsync();
        await SignInAdminAsync(fx);
        var spammer = await fx.SeedUserAsync("spammer@example.com", "Str0ng!Pass1", AppRoles.Candidate);

        // Two admins (or a double click) both press "Disable".
        Assert.True((await fx.CreateAdminService().SetUserActiveAsync(spammer.Id, active: false)).Success);
        Assert.Equal(ServiceErrorType.Conflict, (await fx.CreateAdminService().SetUserActiveAsync(spammer.Id, active: false)).ErrorType);

        fx.Db.ChangeTracker.Clear();
        Assert.False((await fx.Db.Users.AsNoTracking().SingleAsync(u => u.Id == spammer.Id)).IsActive);
        Assert.Equal(1, await fx.Db.AdminAuditLogs.CountAsync(log => log.Action == AuditActions.UserLock));
        Assert.False(await fx.Db.AdminAuditLogs.AnyAsync(log => log.Action == AuditActions.UserUnlock));
    }

    [Fact]
    public async Task SetUserActive_DecidesOnTheStoredState_NotACircuitsStaleCopy()
    {
        await using var fx = await TestFixture.CreateAsync();
        await SignInAdminAsync(fx);
        var user = await fx.SeedUserAsync("stale@example.com", "Str0ng!Pass1", AppRoles.Candidate);

        // Circuit A (fx.Db lives as long as the admin's tab) disables the user and keeps it tracked.
        var circuitA = fx.CreateAdminService();
        Assert.True((await circuitA.SetUserActiveAsync(user.Id, active: false)).Success);

        // Circuit B (another admin, own context) enables the user again.
        using var scopeB = fx.Services.CreateScope();
        var dbB = scopeB.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var circuitB = new AdminService(dbB, fx.UserManager, fx.RoleManager,
            new AdminAuditService(dbB, fx.HttpContextAccessor, fx.AuthStateProvider));
        Assert.True((await circuitB.SetUserActiveAsync(user.Id, active: true)).Success);

        // A's list now shows "Active"; A presses "Disable", which must disable (not re-enable).
        Assert.True((await circuitA.SetUserActiveAsync(user.Id, active: false)).Success);

        Assert.False(await dbB.Users.AsNoTracking().Where(u => u.Id == user.Id).Select(u => u.IsActive).SingleAsync());
        var last = await dbB.AdminAuditLogs.AsNoTracking().OrderByDescending(log => log.Id).FirstAsync();
        Assert.Equal(AuditActions.UserLock, last.Action);
    }

    // ------------------------------------------------------------------ report

    [Fact]
    public async Task Report_CountsAnUpgradedEmployerInTheMonthItJoined()
    {
        await using var fx = await TestFixture.CreateAsync();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 15, 0, 0, 0, TimeSpan.Zero));
        var user = await fx.SeedUserAsync("upgrader@example.com", "Str0ng!Pass1", AppRoles.Candidate);
        Assert.True((await fx.RoleManager.CreateAsync(new IdentityRole(AppRoles.Employer))).Succeeded);
        Assert.True((await fx.UserManager.AddToRoleAsync(user, AppRoles.Employer)).Succeeded);
        user.CreatedAt = new DateTime(2026, 8, 10, 0, 0, 0, DateTimeKind.Utc);
        Assert.True((await fx.UserManager.UpdateAsync(user)).Succeeded);
        var company = await MatchTestData.CreateCompanyAsync(fx);
        fx.Db.Employers.Add(new Employer
        {
            UserId = user.Id, CompanyProfileId = company.Id, FullName = "U", MembershipStatus = MembershipStatus.Active,
            JoinedAt = new DateTime(2026, 11, 10, 0, 0, 0, DateTimeKind.Utc)
        });
        await fx.Db.SaveChangesAsync();

        var report = (await new AdminReportService(fx.Db, clock).GetReportAsync(6)).Data!;

        var august = report.Months.Single(row => row is { Year: 2026, Month: 8 });
        var november = report.Months.Single(row => row is { Year: 2026, Month: 11 });
        Assert.Equal(1, august.NewCandidates);
        Assert.Equal(0, august.NewEmployers);
        Assert.Equal(1, november.NewEmployers);
    }

    // ------------------------------------------------------------------ dispute view

    [Fact]
    public async Task EmployerMessage_CarriesTheJob_SoTheDisputeViewFindsIt()
    {
        await using var fx = await TestFixture.CreateAsync();
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var owner = await MatchTestData.CreateEmployerAsync(fx, company.Id, "hr@example.com");
        var job = await MatchTestData.CreateJobAsync(fx, company.Id, [], title: "Backend dev");
        var (candidate, resume) = await MatchTestData.CreateCandidateAsync(fx, "dana@example.com");
        var application = await MatchTestData.CreateApplicationAsync(fx, job, resume, candidate, ApplicationStatus.Interviewing);
        application.AppliedAt = DateTime.UtcNow.AddDays(-1);
        await fx.Db.SaveChangesAsync();

        // A free-form message that never quotes the job title.
        var sent = await new EmployerNotificationService(new ApplicantRepository(fx.Db), TimeProvider.System).NotifyAsync(
            owner.UserId, application.Id, new SendNotificationRequest { Title = "Next steps", Content = "Please bring your ID." });
        Assert.True(sent.Success, string.Join("; ", sent.Errors));

        fx.Db.ChangeTracker.Clear();
        var stored = await fx.Db.Notifications.AsNoTracking().SingleAsync(n => n.UserId == candidate.UserId);
        Assert.Equal(job.Id, stored.RelatedJobPostingId);
        var detail = (await new AdminApplicationService(fx.Db).GetDetailAsync(application.Id)).Data!;
        Assert.Contains(detail.Messages, message => message.Title == "Next steps");
    }
}
