using hotjob.Data;
using hotjob.Models;
using hotjob.Models.Application;using hotjob.Models.Billing;using hotjob.Models.Job;
using hotjob.Models.Users;
using hotjob.Services.Billing;
using hotjob.Services.Job;
using hotjob.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;using Microsoft.Extensions.Logging.Abstractions;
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

        var push = new RecordingBroadcaster();
        var expired = await JobExpiryService.ExpireAsync(fx.Db, now, broadcaster: push);

        Assert.Equal(1, expired);
        Assert.Contains(candidate.UserId, push.UserIds);
        Assert.Contains(owner.UserId, push.UserIds);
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

    [Fact]
    public async Task ExpireAsync_ZeroOpenApplications_StillNotifiesEmployers()
    {
        await using var fx = await TestFixture.CreateAsync();
        var now = new DateTime(2026, 11, 17, 12, 0, 0, DateTimeKind.Utc);
        var company = new CompanyProfile { CompanyName = "Expiry Zero Co", Status = CompanyStatus.Approved };
        fx.Db.CompanyProfiles.Add(company);
        await fx.Db.SaveChangesAsync();
        var owner = await MatchTestData.CreateEmployerAsync(fx, company.Id, "expiry-zero-owner@example.com");
        var job = NewJob(company.Id, "Quiet expiring role", JobStatus.Published, now.AddDays(-1));
        fx.Db.JobPostings.Add(job);
        await fx.Db.SaveChangesAsync();
        fx.Db.ChangeTracker.Clear();

        var push = new RecordingBroadcaster();
        var expired = await JobExpiryService.ExpireAsync(fx.Db, now, broadcaster: push);

        Assert.Equal(1, expired);
        var note = Assert.Single(await fx.Db.Notifications.AsNoTracking().ToListAsync());
        Assert.Equal(owner.UserId, note.UserId);
        Assert.Equal(NotificationKinds.JobExpired, note.Kind);
        Assert.Equal(job.Id, note.RelatedJobPostingId);
        Assert.Contains("expired and is no longer open.", note.Content);
        Assert.DoesNotContain("applications were closed", note.Content);
        Assert.Equal([owner.UserId], push.UserIds);
    }

    [Fact]
    public async Task ExpireAsync_OneJobFails_OthersStillExpire()
    {
        await using var fx = await TestFixture.CreateAsync();
        var now = new DateTime(2026, 11, 17, 12, 0, 0, DateTimeKind.Utc);
        var company = new CompanyProfile { CompanyName = "Expiry Poison Co", Status = CompanyStatus.Approved };
        fx.Db.CompanyProfiles.Add(company);
        await fx.Db.SaveChangesAsync();
        var poisonJob = NewJob(company.Id, "Poison role", JobStatus.Published, now.AddDays(-1));
        var goodJob = NewJob(company.Id, "Good role", JobStatus.Published, now.AddDays(-1));
        fx.Db.JobPostings.AddRange(poisonJob, goodJob);
        await fx.Db.SaveChangesAsync();
        var (poisonCandidate, poisonResume) = await MatchTestData.CreateCandidateAsync(fx, "poison-candidate@example.com", ("C#", 2));
        var (goodCandidate, goodResume) = await MatchTestData.CreateCandidateAsync(fx, "good-candidate@example.com", ("C#", 3));
        var poisonApp = await MatchTestData.CreateApplicationAsync(fx, poisonJob, poisonResume, poisonCandidate, ApplicationStatus.Pending);
        var goodApp = await MatchTestData.CreateApplicationAsync(fx, goodJob, goodResume, goodCandidate, ApplicationStatus.Pending);
        fx.Db.ChangeTracker.Clear();

        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(fx.Connection)
            .AddInterceptors(new FailHistorySaveForApplicationInterceptor(poisonApp.Id))
            .Options;
        await using var db = new ApplicationDbContext(options);

        var expired = await JobExpiryService.ExpireAsync(db, now);

        // Poison job (lower id, processed first) rolled back alone; the good job committed.
        Assert.Equal(1, expired);
        fx.Db.ChangeTracker.Clear();
        var statuses = await fx.Db.JobPostings.AsNoTracking().ToDictionaryAsync(j => j.Id, j => j.Status);
        Assert.Equal(JobStatus.Published, statuses[poisonJob.Id]);
        Assert.Equal(JobStatus.Expired, statuses[goodJob.Id]);
        var applications = await fx.Db.Applications.AsNoTracking().ToDictionaryAsync(a => a.Id, a => a.CurrentStatus);
        Assert.Equal(ApplicationStatus.Pending, applications[poisonApp.Id]);
        Assert.Equal(ApplicationStatus.Rejected, applications[goodApp.Id]);
        var history = Assert.Single(await fx.Db.ApplicationStatusHistories.AsNoTracking().ToListAsync());
        Assert.Equal(goodApp.Id, history.ApplicationId);
    }

    private sealed class FailHistorySaveForApplicationInterceptor(int applicationId) : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<ApplicationStatusHistory>()
                .Any(entry => entry.State == EntityState.Added && entry.Entity.ApplicationId == applicationId))
            {
                throw new InvalidOperationException("Injected poison-job save failure.");
            }

            return ValueTask.FromResult(result);
        }
    }

    private static JobPosting NewJob(
        int companyId,
        string title,
        JobStatus status,
        DateTime? expiryDate,
        DateTime? createdAt = null) =>
        new()
        {
            CompanyProfileId = companyId,
            Title = title,
            Description = "d",
            Status = status,
            ExpiryDate = expiryDate,
            CreatedAt = createdAt ?? new DateTime(2026, 11, 17, 12, 0, 0, DateTimeKind.Utc)
        };
}
