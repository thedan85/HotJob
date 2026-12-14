using hotjob.Models;
using hotjob.Models.Application;
using hotjob.Models.Job;
using hotjob.Models.Users;
using hotjob.Services.Job;
using hotjob.Tests.Support;
using Microsoft.EntityFrameworkCore;

namespace hotjob.Tests.JobTests;

public sealed class JobExpiryTests
{
    [Fact]
    public async Task ExpireAsync_OnlyPublishedPastDeadline()
    {
        await using var fx = await TestFixture.CreateAsync();
        var company = new CompanyProfile { CompanyName = "Expiry Co", Status = CompanyStatus.Approved };
        fx.Db.CompanyProfiles.Add(company);
        await fx.Db.SaveChangesAsync();

        var now = new DateTime(2026, 11, 17, 12, 0, 0, DateTimeKind.Utc);
        fx.Db.JobPostings.AddRange(
            NewJob(company.Id, "Past deadline", JobStatus.Published, now.AddDays(-1)),
            NewJob(company.Id, "No deadline", JobStatus.Published, null),
            NewJob(company.Id, "Future deadline", JobStatus.Published, now.AddDays(1)),
            NewJob(company.Id, "Already closed", JobStatus.Closed, now.AddDays(-1)),
            NewJob(company.Id, "Draft past deadline", JobStatus.Draft, now.AddDays(-1)));
        await fx.Db.SaveChangesAsync();

        var expired = await JobExpiryService.ExpireAsync(fx.Db, now);

        Assert.Equal(1, expired);
        var statuses = await fx.Db.JobPostings
            .AsNoTracking()
            .OrderBy(job => job.Title)
            .ToDictionaryAsync(job => job.Title, job => job.Status);
        Assert.Equal(JobStatus.Expired, statuses["Past deadline"]);
        Assert.Equal(JobStatus.Published, statuses["No deadline"]);
        Assert.Equal(JobStatus.Published, statuses["Future deadline"]);
        Assert.Equal(JobStatus.Closed, statuses["Already closed"]);
        Assert.Equal(JobStatus.Draft, statuses["Draft past deadline"]);
    }

    [Fact]
    public async Task ExpireAsync_ClosesOpenApplicationsCancelsInterviewAndIsIdempotent()
    {
        await using var fx = await TestFixture.CreateAsync();
        var now = new DateTime(2026, 11, 17, 12, 0, 0, DateTimeKind.Utc);
        var company = new CompanyProfile { CompanyName = "Expiry Cascade Co", Status = CompanyStatus.Approved };
        fx.Db.CompanyProfiles.Add(company);
        await fx.Db.SaveChangesAsync();
        var owner = await MatchTestData.CreateEmployerAsync(fx, company.Id, "expiry-owner@example.com");
        var job = NewJob(company.Id, "Expiring role", JobStatus.Published, now.AddDays(-1));
        fx.Db.JobPostings.Add(job);
        await fx.Db.SaveChangesAsync();
        var (candidate, resume) = await MatchTestData.CreateCandidateAsync(fx, "expiry-candidate@example.com", ("C#", 2));
        var (offeredCandidate, offeredResume) = await MatchTestData.CreateCandidateAsync(fx, "expiry-offered@example.com", ("C#", 3));
        var interviewing = await MatchTestData.CreateApplicationAsync(fx, job, resume, candidate, ApplicationStatus.Interviewing);
        var offered = await MatchTestData.CreateApplicationAsync(fx, job, offeredResume, offeredCandidate, ApplicationStatus.Offered);
        var interview = new Interview
        {
            ApplicationId = interviewing.Id,
            InterviewDate = now.AddDays(2),
            LocationOrLink = "Zoom",
            Status = InterviewStatus.Scheduled
        };
        fx.Db.Interviews.Add(interview);
        await fx.Db.SaveChangesAsync();
        fx.Db.ChangeTracker.Clear();

        var expired = await JobExpiryService.ExpireAsync(fx.Db, now);

        Assert.Equal(1, expired);
        fx.Db.ChangeTracker.Clear();
        Assert.Equal(JobStatus.Expired, (await fx.Db.JobPostings.AsNoTracking().SingleAsync(j => j.Id == job.Id)).Status);
        var applications = await fx.Db.Applications.AsNoTracking().ToDictionaryAsync(a => a.Id, a => a.CurrentStatus);
        Assert.Equal(ApplicationStatus.Rejected, applications[interviewing.Id]);
        Assert.Equal(ApplicationStatus.Offered, applications[offered.Id]);
        var storedInterview = await fx.Db.Interviews.AsNoTracking().SingleAsync(i => i.Id == interview.Id);
        Assert.Equal(InterviewStatus.Cancelled, storedInterview.Status);
        Assert.Equal(1L, storedInterview.Revision);

        var history = Assert.Single(await fx.Db.ApplicationStatusHistories.AsNoTracking().ToListAsync());
        Assert.Equal(ApplicationHistoryNotes.JobExpired, history.Notes);
        Assert.Null(history.ChangedByUserId);

        var notifications = await fx.Db.Notifications.AsNoTracking().ToListAsync();
        var candidateNote = Assert.Single(notifications, n => n.UserId == candidate.UserId);
        Assert.Equal("Application closed", candidateNote.Title);
        Assert.Equal(job.Id, candidateNote.RelatedJobPostingId);
        Assert.Contains("interview was cancelled", candidateNote.Content);
        var employerNote = Assert.Single(notifications, n => n.UserId == owner.UserId);
        Assert.Equal(NotificationKinds.JobExpired, employerNote.Kind);
        Assert.Equal("Job expired", employerNote.Title);
        Assert.Equal(job.Id, employerNote.RelatedJobPostingId);
        Assert.DoesNotContain(notifications, n => n.UserId == offeredCandidate.UserId);

        // Second sweep is a no-op: no new histories or notifications.
        fx.Db.ChangeTracker.Clear();
        Assert.Equal(0, await JobExpiryService.ExpireAsync(fx.Db, now));
        Assert.Equal(1, await fx.Db.ApplicationStatusHistories.CountAsync());
        Assert.Equal(2, await fx.Db.Notifications.CountAsync());
    }

    private static JobPosting NewJob(int companyId, string title, JobStatus status, DateTime? expiryDate) =>
        new()
        {
            CompanyProfileId = companyId,
            Title = title,
            Description = "d",
            Status = status,
            ExpiryDate = expiryDate
        };
}
