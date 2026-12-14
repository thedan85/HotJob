using hotjob.Data;
using hotjob.Models;
using hotjob.Models.Application;
using hotjob.Models.Job;
using hotjob.Models.Users;
using hotjob.Tests.Support;
using Microsoft.EntityFrameworkCore;

namespace hotjob.Tests.AdminTests;

/// <summary>
/// Rejecting or deactivating a company takes its jobs off the market: open applications on
/// those jobs are auto-rejected and scheduled interviews cancelled, as on job removal.
/// </summary>
public sealed class AdminCompanyClosureCascadeTests
{
    private const string AdminEmail = "moderator@example.com";

    private static async Task<string> SignInAdminAsync(TestFixture fx)
    {
        var admin = await fx.SeedUserAsync(AdminEmail, role: AppRoles.Admin);
        fx.SignInAdminOnCircuit(admin.Id, AdminEmail);
        return admin.Id;
    }

    [Theory]
    [InlineData("reject", ApplicationHistoryNotes.CompanyRejectedByAdmin, NotificationKinds.CompanyRejected)]
    [InlineData("deactivate", ApplicationHistoryNotes.CompanyDeactivatedByAdmin, NotificationKinds.CompanySuspended)]
    public async Task CompanyRejectOrDeactivate_ClosesJobApplications(string action, string expectedNote, string expectedEmployerKind)
    {
        await using var fx = await TestFixture.CreateAsync();
        var adminId = await SignInAdminAsync(fx);
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var owner = await MatchTestData.CreateEmployerAsync(fx, company.Id, "owner@example.com");
        var job = await MatchTestData.CreateJobAsync(fx, company.Id, [], title: "Backend dev");
        var (pendingCandidate, pendingResume) = await MatchTestData.CreateCandidateAsync(fx, "c1@example.com", ("C#", 2));
        var (interviewingCandidate, interviewingResume) = await MatchTestData.CreateCandidateAsync(fx, "c2@example.com", ("C#", 3));
        var (offeredCandidate, offeredResume) = await MatchTestData.CreateCandidateAsync(fx, "c3@example.com", ("C#", 4));
        var pending = await MatchTestData.CreateApplicationAsync(fx, job, pendingResume, pendingCandidate, ApplicationStatus.Pending);
        var interviewing = await MatchTestData.CreateApplicationAsync(fx, job, interviewingResume, interviewingCandidate, ApplicationStatus.Interviewing);
        var offered = await MatchTestData.CreateApplicationAsync(fx, job, offeredResume, offeredCandidate, ApplicationStatus.Offered);
        var interview = new Interview
        {
            ApplicationId = interviewing.Id,
            InterviewDate = DateTime.UtcNow.AddDays(2),
            LocationOrLink = "Zoom",
            Status = InterviewStatus.Scheduled
        };
        fx.Db.Interviews.Add(interview);
        await fx.Db.SaveChangesAsync();
        fx.Db.ChangeTracker.Clear();

        var service = fx.CreateCompanyAdminService();
        var result = action == "reject"
            ? await service.RejectAsync(company.Id, adminId, "Fake licence.")
            : await service.DeactivateAsync(company.Id, adminId, "Fraud reports.");

        Assert.True(result.Success, string.Join("; ", result.Errors));
        fx.Db.ChangeTracker.Clear();
        var storedCompany = await fx.Db.CompanyProfiles.AsNoTracking().SingleAsync(c => c.Id == company.Id);
        if (action == "reject")
            Assert.Equal(CompanyStatus.Rejected, storedCompany.Status);
        else
            Assert.False(storedCompany.IsActive);

        var applications = await fx.Db.Applications.AsNoTracking().ToDictionaryAsync(a => a.Id, a => a.CurrentStatus);
        Assert.Equal(ApplicationStatus.Rejected, applications[pending.Id]);
        Assert.Equal(ApplicationStatus.Rejected, applications[interviewing.Id]);
        Assert.Equal(ApplicationStatus.Offered, applications[offered.Id]);

        var storedInterview = await fx.Db.Interviews.AsNoTracking().SingleAsync(i => i.Id == interview.Id);
        Assert.Equal(InterviewStatus.Cancelled, storedInterview.Status);
        Assert.Equal(1L, storedInterview.Revision);

        var history = await fx.Db.ApplicationStatusHistories.AsNoTracking().ToListAsync();
        Assert.Equal(2, history.Count);
        Assert.All(history, row =>
        {
            Assert.Equal(expectedNote, row.Notes);
            Assert.Equal(adminId, row.ChangedByUserId);
        });

        var notifications = await fx.Db.Notifications.AsNoTracking().ToListAsync();
        Assert.Equal(2, notifications.Count(n => n.Title == "Application closed"));
        Assert.All(notifications.Where(n => n.Title == "Application closed"),
            n => Assert.Equal(job.Id, n.RelatedJobPostingId));
        var employerNote = Assert.Single(notifications, n => n.UserId == owner.UserId);
        Assert.Equal(expectedEmployerKind, employerNote.Kind);
        Assert.DoesNotContain(notifications, n => n.UserId == offeredCandidate.UserId);
    }
}
