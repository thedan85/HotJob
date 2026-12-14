using hotjob.Data;
using hotjob.DTOs.Authentication;
using hotjob.Models;
using hotjob.Models.Application;
using hotjob.Models.Job;
using hotjob.Models.Resume;
using hotjob.Models.Users;
using hotjob.Services.Common;
using hotjob.Tests.Support;
using Microsoft.EntityFrameworkCore;

namespace hotjob.Tests;

public sealed class UpgradeToEmployerTests
{
    private static async Task<ApplicationUser> SeedCandidateAsync(TestFixture fx, string email = "cand@example.com")
    {
        var result = await fx.Service.RegisterAsync(new RegisterAccountRequest
        {
            Email = email,
            Password = "Str0ng!Pass1",
            FullName = "Candidate Person",
            AccountType = AccountType.Candidate
        });
        Assert.True(result.Success, string.Join("; ", result.Errors));
        var user = await fx.UserManager.FindByEmailAsync(email);
        Assert.NotNull(user);
        return user!;
    }

    [Fact]
    public async Task Upgrade_Candidate_NewCompany_OwnerActive_RoleAdded_CandidateKept()
    {
        await using var fx = await TestFixture.CreateAsync();
        var user = await SeedCandidateAsync(fx);

        var result = await fx.Service.UpgradeToEmployerAsync(user.Id, new UpgradeToEmployerRequest
        {
            FullName = "Candidate Person",
            Position = "CTO",
            CompanyName = "New Startup"
        });

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.True(result.Data!.HasEmployerProfile);
        Assert.True(result.Data.HasCandidateProfile);

        Assert.True(await fx.UserManager.IsInRoleAsync(user, AppRoles.Employer));
        Assert.True(await fx.UserManager.IsInRoleAsync(user, AppRoles.Candidate));

        var employer = await fx.Db.Employers.Include(e => e.Company).SingleAsync(e => e.UserId == user.Id);
        Assert.True(employer.IsOwner);
        Assert.Equal(MembershipStatus.Active, employer.MembershipStatus);
        Assert.Equal("CTO", employer.Position);
        Assert.Equal("New Startup", employer.Company.CompanyName);
        Assert.Equal(CompanyStatus.Pending, employer.Company.Status);
    }

    [Fact]
    public async Task Upgrade_WithdrawsOpenApplications_CancelsInterviews_KeepsOffered()
    {
        await using var fx = await TestFixture.CreateAsync();
        var user = await SeedCandidateAsync(fx);
        var candidate = await fx.Db.Candidates.SingleAsync(c => c.UserId == user.Id);

        var company = new CompanyProfile { CompanyName = "Target Co", Status = CompanyStatus.Approved };
        fx.Db.CompanyProfiles.Add(company);
        var owner = new ApplicationUser { UserName = "owner@example.com", Email = "owner@example.com", EmailConfirmed = true };
        Assert.True((await fx.UserManager.CreateAsync(owner, "Str0ng!Pass1")).Succeeded);
        fx.Db.Employers.Add(new Employer
        {
            UserId = owner.Id,
            CompanyProfileId = company.Id,
            FullName = "Owner",
            IsOwner = true,
            MembershipStatus = MembershipStatus.Active,
            IsActive = true
        });
        var job = new JobPosting { CompanyProfileId = company.Id, Title = "Dev", Description = "Build", Status = JobStatus.Published };
        var job2 = new JobPosting { CompanyProfileId = company.Id, Title = "Ops", Description = "Run", Status = JobStatus.Published };
        var job3 = new JobPosting { CompanyProfileId = company.Id, Title = "QA", Description = "Verify", Status = JobStatus.Published };
        fx.Db.JobPostings.AddRange(job, job2, job3);
        var resume = new Resume { CandidateId = candidate.Id, Title = "CV", FileUrl = "/uploads/cv/1/cv.pdf" };
        fx.Db.Resumes.Add(resume);
        await fx.Db.SaveChangesAsync();

        var pending = new Application { JobPostingId = job.Id, ResumeId = resume.Id, CandidateId = candidate.Id, CurrentStatus = ApplicationStatus.Pending };
        var interviewing = new Application { JobPostingId = job2.Id, ResumeId = resume.Id, CandidateId = candidate.Id, CurrentStatus = ApplicationStatus.Interviewing };
        var offered = new Application { JobPostingId = job3.Id, ResumeId = resume.Id, CandidateId = candidate.Id, CurrentStatus = ApplicationStatus.Offered };
        fx.Db.Applications.AddRange(pending, interviewing, offered);
        await fx.Db.SaveChangesAsync();
        var interview = new Interview { ApplicationId = interviewing.Id, InterviewDate = DateTime.UtcNow.AddDays(1) };
        fx.Db.Interviews.Add(interview);
        await fx.Db.SaveChangesAsync();
        var pendingId = pending.Id;
        var interviewingId = interviewing.Id;
        var offeredId = offered.Id;
        var interviewId = interview.Id;
        fx.Db.ChangeTracker.Clear();

        var result = await fx.Service.UpgradeToEmployerAsync(user.Id, new UpgradeToEmployerRequest
        {
            FullName = "Candidate Person",
            CompanyProfileId = company.Id
        });

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal(ApplicationStatus.Withdrawn, (await fx.Db.Applications.AsNoTracking().SingleAsync(a => a.Id == pendingId)).CurrentStatus);
        Assert.Equal(ApplicationStatus.Withdrawn, (await fx.Db.Applications.AsNoTracking().SingleAsync(a => a.Id == interviewingId)).CurrentStatus);
        Assert.Equal(ApplicationStatus.Offered, (await fx.Db.Applications.AsNoTracking().SingleAsync(a => a.Id == offeredId)).CurrentStatus);

        var histories = await fx.Db.ApplicationStatusHistories.AsNoTracking()
            .Where(h => h.ApplicationId == pendingId || h.ApplicationId == interviewingId)
            .ToListAsync();
        Assert.Equal(2, histories.Count);
        Assert.All(histories, h =>
        {
            Assert.Equal(ApplicationStatus.Withdrawn, h.Status);
            Assert.Equal(ApplicationHistoryNotes.CandidateBecameEmployer, h.Notes);
            Assert.Equal(user.Id, h.ChangedByUserId);
        });

        var reloadedInterview = await fx.Db.Interviews.AsNoTracking().SingleAsync(i => i.Id == interviewId);
        Assert.Equal(InterviewStatus.Cancelled, reloadedInterview.Status);
        Assert.Equal(1, reloadedInterview.Revision);

        Assert.Contains(await fx.Db.Notifications.AsNoTracking().ToListAsync(),
            n => n.UserId == owner.Id && n.Kind == NotificationKinds.ApplicationWithdrawn);
    }

    [Fact]
    public async Task Upgrade_Candidate_JoinApprovedCompany_PendingNonOwner()
    {
        await using var fx = await TestFixture.CreateAsync();
        fx.Db.CompanyProfiles.Add(new CompanyProfile { CompanyName = "Approved Co", Status = CompanyStatus.Approved });
        await fx.Db.SaveChangesAsync();
        var approved = await fx.Db.CompanyProfiles.SingleAsync(c => c.CompanyName == "Approved Co");
        var user = await SeedCandidateAsync(fx);

        var result = await fx.Service.UpgradeToEmployerAsync(user.Id, new UpgradeToEmployerRequest
        {
            FullName = "Candidate Person",
            CompanyProfileId = approved.Id
        });

        Assert.True(result.Success, string.Join("; ", result.Errors));
        var employer = await fx.Db.Employers.SingleAsync(e => e.UserId == user.Id);
        Assert.False(employer.IsOwner);
        Assert.Equal(MembershipStatus.Pending, employer.MembershipStatus);
        Assert.Equal(approved.Id, employer.CompanyProfileId);
    }

    [Fact]
    public async Task Upgrade_AlreadyEmployer_ReturnsConflict_AndKeepsSingleProfile()
    {
        await using var fx = await TestFixture.CreateAsync();
        var employer = await fx.Service.RegisterAsync(new RegisterAccountRequest
        {
            Email = "boss@example.com",
            Password = "Str0ng!Pass1",
            FullName = "Boss Person",
            AccountType = AccountType.Employer,
            CompanyName = "Boss Co"
        });
        Assert.True(employer.Success);
        var user = await fx.UserManager.FindByEmailAsync("boss@example.com");

        var result = await fx.Service.UpgradeToEmployerAsync(user!.Id, new UpgradeToEmployerRequest
        {
            FullName = "Boss Person",
            CompanyName = "Another Co"
        });

        Assert.False(result.Success);
        Assert.Equal(ServiceErrorType.Conflict, result.ErrorType);
        Assert.Equal(1, await fx.Db.Employers.CountAsync(e => e.UserId == user.Id));
        Assert.Equal(0, await fx.Db.CompanyProfiles.CountAsync(c => c.CompanyName == "Another Co"));
    }

    [Fact]
    public async Task RejectedMembershipCanUpgradeAgain()
    {
        await using var fx = await TestFixture.CreateAsync();
        var oldCompany = new CompanyProfile { CompanyName = "Old Co", Status = CompanyStatus.Approved };
        fx.Db.CompanyProfiles.Add(oldCompany);
        await fx.Db.SaveChangesAsync();
        var user = await SeedCandidateAsync(fx);
        fx.Db.Employers.Add(new Employer
        {
            UserId = user.Id,
            CompanyProfileId = oldCompany.Id,
            FullName = "Candidate Person",
            IsOwner = false,
            MembershipStatus = MembershipStatus.Rejected,
            IsActive = false
        });
        await fx.Db.SaveChangesAsync();
        fx.Db.ChangeTracker.Clear();

        var result = await fx.Service.UpgradeToEmployerAsync(user.Id, new UpgradeToEmployerRequest
        {
            FullName = "Candidate Person",
            Position = "CTO",
            CompanyName = "New Startup"
        });

        Assert.True(result.Success, string.Join("; ", result.Errors));
        var employer = await fx.Db.Employers.Include(e => e.Company).SingleAsync(e => e.UserId == user.Id);
        Assert.True(employer.IsOwner);
        Assert.True(employer.IsActive);
        Assert.Equal(MembershipStatus.Active, employer.MembershipStatus);
        Assert.Equal("New Startup", employer.Company.CompanyName);
        Assert.Equal(1, await fx.Db.Employers.CountAsync(e => e.UserId == user.Id));
        Assert.True(await fx.UserManager.IsInRoleAsync(user, AppRoles.Employer));
    }

    [Fact]
    public async Task InactiveMembershipCanUpgradeAgain()
    {
        await using var fx = await TestFixture.CreateAsync();
        var oldCompany = new CompanyProfile { CompanyName = "Old Co", Status = CompanyStatus.Approved };
        fx.Db.CompanyProfiles.Add(oldCompany);
        await fx.Db.SaveChangesAsync();
        var user = await SeedCandidateAsync(fx);
        fx.Db.Employers.Add(new Employer
        {
            UserId = user.Id,
            CompanyProfileId = oldCompany.Id,
            FullName = "Candidate Person",
            MembershipStatus = MembershipStatus.Active,
            IsActive = false
        });
        await fx.Db.SaveChangesAsync();
        fx.Db.ChangeTracker.Clear();

        var result = await fx.Service.UpgradeToEmployerAsync(user.Id, new UpgradeToEmployerRequest
        {
            FullName = "Candidate Person",
            CompanyName = "Revived Co"
        });

        Assert.True(result.Success, string.Join("; ", result.Errors));
    }

    [Fact]
    public async Task AdminDeactivatedMembership_CanUpgradeAgain_RowReused()
    {
        await using var fx = await TestFixture.CreateAsync();
        var oldCompany = new CompanyProfile { CompanyName = "Old Co", Status = CompanyStatus.Approved };
        fx.Db.CompanyProfiles.Add(oldCompany);
        await fx.Db.SaveChangesAsync();
        var user = await SeedCandidateAsync(fx);
        var deactivatedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        fx.Db.Employers.Add(new Employer
        {
            UserId = user.Id,
            CompanyProfileId = oldCompany.Id,
            FullName = "Candidate Person",
            MembershipStatus = MembershipStatus.Active,
            IsActive = false,
            DeactivatedByAdminId = "admin-1",
            DeactivatedAt = deactivatedAt,
            DeactivationReason = "policy"
        });
        await fx.Db.SaveChangesAsync();
        fx.Db.ChangeTracker.Clear();

        var result = await fx.Service.UpgradeToEmployerAsync(user.Id, new UpgradeToEmployerRequest
        {
            FullName = "Candidate Person",
            CompanyName = "Sneaky Co"
        });

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal(1, await fx.Db.CompanyProfiles.CountAsync(c => c.CompanyName == "Sneaky Co"));
        var row = await fx.Db.Employers.AsNoTracking().SingleAsync(e => e.UserId == user.Id);
        Assert.True(row.IsActive);
        Assert.Null(row.DeactivatedByAdminId);
        Assert.Null(row.DeactivatedAt);
        Assert.Null(row.DeactivationReason);
        Assert.NotEqual(oldCompany.Id, row.CompanyProfileId);
        Assert.Equal(1, await fx.Db.Employers.CountAsync(e => e.UserId == user.Id));
    }

    [Fact]
    public async Task OwnerRemovedMembership_CanUpgradeAgain()
    {
        await using var fx = await TestFixture.CreateAsync();
        var oldCompany = new CompanyProfile { CompanyName = "Old Co", Status = CompanyStatus.Approved };
        fx.Db.CompanyProfiles.Add(oldCompany);
        await fx.Db.SaveChangesAsync();
        var user = await SeedCandidateAsync(fx);
        // CompanyService.RemoveMemberAsync shape: Rejected + IsActive=false +
        // DeactivatedByAdminId = removing owner's id.
        fx.Db.Employers.Add(new Employer
        {
            UserId = user.Id,
            CompanyProfileId = oldCompany.Id,
            FullName = "Candidate Person",
            MembershipStatus = MembershipStatus.Rejected,
            IsActive = false,
            DeactivatedByAdminId = "owner-1",
            DeactivatedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            DeactivationReason = "Removed by the company owner."
        });
        await fx.Db.SaveChangesAsync();
        fx.Db.ChangeTracker.Clear();

        var result = await fx.Service.UpgradeToEmployerAsync(user.Id, new UpgradeToEmployerRequest
        {
            FullName = "Candidate Person",
            CompanyName = "Fresh Co"
        });

        Assert.True(result.Success, string.Join("; ", result.Errors));
        var employer = await fx.Db.Employers.Include(e => e.Company).SingleAsync(e => e.UserId == user.Id);
        Assert.Equal(MembershipStatus.Active, employer.MembershipStatus);
        Assert.Equal("Fresh Co", employer.Company.CompanyName);
        Assert.Null(employer.DeactivatedByAdminId);
    }

    [Fact]
    public async Task Upgrade_MissingCompany_ReturnsNotFound_AndNoEmployerProfile()
    {
        await using var fx = await TestFixture.CreateAsync();
        var user = await SeedCandidateAsync(fx);

        var result = await fx.Service.UpgradeToEmployerAsync(user.Id, new UpgradeToEmployerRequest
        {
            FullName = "Candidate Person",
            CompanyProfileId = 999999
        });

        Assert.False(result.Success);
        Assert.Equal(ServiceErrorType.NotFound, result.ErrorType);
        Assert.Equal(0, await fx.Db.Employers.CountAsync(e => e.UserId == user.Id));
        Assert.False(await fx.UserManager.IsInRoleAsync(user, AppRoles.Employer));
    }

    [Fact]
    public async Task Upgrade_NoCompanyChosen_ReturnsValidation_AndNoEmployerProfile()
    {
        await using var fx = await TestFixture.CreateAsync();
        var user = await SeedCandidateAsync(fx);

        var result = await fx.Service.UpgradeToEmployerAsync(user.Id, new UpgradeToEmployerRequest
        {
            FullName = "Candidate Person"
        });

        Assert.False(result.Success);
        Assert.Equal(ServiceErrorType.Validation, result.ErrorType);
        Assert.Equal(0, await fx.Db.Employers.CountAsync(e => e.UserId == user.Id));
    }

    [Theory]
    [InlineData(CompanyStatus.Pending, true)]
    [InlineData(CompanyStatus.Approved, false)]
    [InlineData(CompanyStatus.Rejected, true)]
    public async Task Upgrade_JoinUnavailableCompany_ReturnsConflict(CompanyStatus status, bool isActive)
    {
        await using var fx = await TestFixture.CreateAsync();
        fx.Db.CompanyProfiles.Add(new CompanyProfile { CompanyName = "Unavailable Co", Status = status, IsActive = isActive });
        await fx.Db.SaveChangesAsync();
        var company = await fx.Db.CompanyProfiles.SingleAsync();
        var user = await SeedCandidateAsync(fx);

        var result = await fx.Service.UpgradeToEmployerAsync(user.Id, new UpgradeToEmployerRequest
        {
            FullName = "Candidate Person",
            CompanyProfileId = company.Id
        });

        Assert.False(result.Success);
        Assert.Equal(ServiceErrorType.Conflict, result.ErrorType);
        Assert.Equal(0, await fx.Db.Employers.CountAsync(e => e.UserId == user.Id));
    }

    [Fact]
    public async Task Upgrade_UnknownUser_ReturnsNotFound()
    {
        await using var fx = await TestFixture.CreateAsync();

        var result = await fx.Service.UpgradeToEmployerAsync("does-not-exist", new UpgradeToEmployerRequest
        {
            FullName = "Ghost",
            CompanyName = "Ghost Co"
        });

        Assert.False(result.Success);
        Assert.Equal(ServiceErrorType.NotFound, result.ErrorType);
    }
}
