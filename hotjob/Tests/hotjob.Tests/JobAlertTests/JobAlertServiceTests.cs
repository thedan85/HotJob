using hotjob.Data;
using hotjob.DTOs.ML;
using hotjob.Models;
using hotjob.Models.ML;
using hotjob.Models.Job;
using hotjob.Models.Users;
using hotjob.Services.Billing;
using hotjob.Services.Common;
using hotjob.Services.JobAlerts;
using hotjob.Services.ML;
using hotjob.Services.Notifications;
using hotjob.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace hotjob.Tests.JobAlertTests;

/// <summary>Job alert generation and read-side isolation (contract D11).</summary>
public sealed class JobAlertServiceTests
{
    private static readonly DateTimeOffset Start = new(2026, 10, 27, 9, 0, 0, TimeSpan.Zero);

    private static JobAlertService CreateService(
        TestFixture fx,
        TempModelDirectory temp,
        FakeTimeProvider clock,
        IMatchScoreService? scores = null,
        int minMatchPercent = 60,
        INotificationBroadcaster? broadcaster = null,
        ILogger<JobAlertService>? logger = null)
    {
        var premium = new CandidatePremiumService(fx.Db, clock);
        scores ??= new MatchScoreService(
            fx.Db,
            temp.CreateStore(),
            premium,
            Options.Create(temp.CreateOptions()),
            clock,
            NullLogger<MatchScoreService>.Instance);

        return new JobAlertService(
            fx.Db,
            scores,
            Options.Create(new JobAlertsOptions { MinMatchPercent = minMatchPercent }),
            clock,
            logger ?? NullLogger<JobAlertService>.Instance,
            broadcaster);
    }

    private static async Task MakePremiumAsync(TestFixture fx, Candidate candidate, DateTime until)
    {
        var row = await fx.Db.Candidates.SingleAsync(row => row.Id == candidate.Id);
        row.PremiumUntil = until;
        await fx.Db.SaveChangesAsync();
    }

    [Fact]
    public async Task PublishedJob_NotifiesEveryCandidateAtOrAboveThreshold()
    {
        await using var fx = await TestFixture.CreateAsync();
        using var temp = new TempModelDirectory();
        var clock = new FakeTimeProvider(Start);

        var high = await MatchTestData.CreateCandidateAsync(fx, "high@example.com", ("C#", 3), ("SQL", 3));
        var low = await MatchTestData.CreateCandidateAsync(fx, "low@example.com", ("C#", 3));
        var free = await MatchTestData.CreateCandidateAsync(fx, "free@example.com", ("C#", 3), ("SQL", 3));
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var csharp = await MatchTestData.GetOrCreateSkillAsync(fx, "C#");
        var sql = await MatchTestData.GetOrCreateSkillAsync(fx, "SQL");
        var job = await MatchTestData.CreateJobAsync(
            fx, company.Id, [(csharp.Id, 10), (sql.Id, 10)], title: "Backend engineer");

        var broadcaster = new RecordingBroadcaster();
        var created = await CreateService(fx, temp, clock, broadcaster: broadcaster).NotifyForPublishedJobAsync(job.Id);

        Assert.Equal(2, created);
        Assert.Equal(2, broadcaster.UserIds.Count);
        Assert.Contains(high.Candidate.UserId, broadcaster.UserIds);
        Assert.Contains(free.Candidate.UserId, broadcaster.UserIds);
        var alerts = await fx.Db.Notifications.ToListAsync();
        Assert.Equal(2, alerts.Count);
        Assert.All(alerts, alert =>
        {
            Assert.Equal(NotificationKinds.JobAlert, alert.Kind);
            Assert.Equal(job.Id, alert.RelatedJobPostingId);
            Assert.Contains("Backend engineer", alert.Title);
            Assert.Contains(company.CompanyName, alert.Content);
            Assert.Contains("100%", alert.Content);
            Assert.False(alert.IsRead);
            Assert.Equal(clock.GetUtcNow().UtcDateTime, alert.CreatedAt);
        });
        Assert.Contains(alerts, alert => alert.UserId == high.Candidate.UserId);
        Assert.Contains(alerts, alert => alert.UserId == free.Candidate.UserId);
        Assert.DoesNotContain(alerts, alert => alert.UserId == low.Candidate.UserId);
    }

    [Fact]
    public async Task NonPublishedOrExpiredJob_DoesNotNotify()
    {
        await using var fx = await TestFixture.CreateAsync();
        using var temp = new TempModelDirectory();
        var clock = new FakeTimeProvider(Start);
        var candidate = await MatchTestData.CreateCandidateAsync(fx, "candidate@example.com", ("C#", 3));
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var csharp = await MatchTestData.GetOrCreateSkillAsync(fx, "C#");
        await MakePremiumAsync(fx, candidate.Candidate, clock.GetUtcNow().UtcDateTime.AddDays(30));

        var draft = await MatchTestData.CreateJobAsync(
            fx, company.Id, [(csharp.Id, 10)], status: JobStatus.Draft);
        var expired = await MatchTestData.CreateJobAsync(
            fx, company.Id, [(csharp.Id, 10)], status: JobStatus.Published);
        expired.ExpiryDate = clock.GetUtcNow().UtcDateTime.AddMinutes(-1);
        await fx.Db.SaveChangesAsync();

        var service = CreateService(fx, temp, clock);

        Assert.Equal(0, await service.NotifyForPublishedJobAsync(draft.Id));
        Assert.Equal(0, await service.NotifyForPublishedJobAsync(expired.Id));
        Assert.Equal(0, await fx.Db.Notifications.CountAsync());
    }

    [Fact]
    public async Task BestOfMultipleResumes_IsUsedForTheAlert()
    {
        await using var fx = await TestFixture.CreateAsync();
        using var temp = new TempModelDirectory();
        var clock = new FakeTimeProvider(Start);
        var candidate = await MatchTestData.CreateCandidateAsync(fx, "multi@example.com", ("C#", 3));
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var csharp = await MatchTestData.GetOrCreateSkillAsync(fx, "C#");
        var sql = await MatchTestData.GetOrCreateSkillAsync(fx, "SQL");
        var job = await MatchTestData.CreateJobAsync(
            fx, company.Id, [(csharp.Id, 10), (sql.Id, 10)]);
        await MakePremiumAsync(fx, candidate.Candidate, clock.GetUtcNow().UtcDateTime.AddDays(30));

        var stronger = new hotjob.Models.Resume.Resume
        {
            CandidateId = candidate.Candidate.Id,
            Title = "Full stack CV",
            ResumeSkills =
            [
                new hotjob.Models.Resume.ResumeSkill { SkillId = csharp.Id, YearsOfExperience = 3 },
                new hotjob.Models.Resume.ResumeSkill { SkillId = sql.Id, YearsOfExperience = 3 }
            ]
        };
        fx.Db.Resumes.Add(stronger);
        await fx.Db.SaveChangesAsync();

        var created = await CreateService(fx, temp, clock).NotifyForPublishedJobAsync(job.Id);

        Assert.Equal(1, created);
        var alert = await fx.Db.Notifications.SingleAsync();
        Assert.Contains("100%", alert.Content);
        var strongerScore = await fx.Db.MatchScores
            .SingleAsync(score => score.ResumeId == stronger.Id && score.JobPostingId == job.Id);
        Assert.Equal(100, strongerScore.MatchPercentage, 6);
    }

    [Fact]
    public async Task PublishingTheSameJobAgain_DoesNotDuplicateAlerts()
    {
        await using var fx = await TestFixture.CreateAsync();
        using var temp = new TempModelDirectory();
        var clock = new FakeTimeProvider(Start);
        var candidate = await MatchTestData.CreateCandidateAsync(fx, "repeat@example.com", ("C#", 3));
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var csharp = await MatchTestData.GetOrCreateSkillAsync(fx, "C#");
        var job = await MatchTestData.CreateJobAsync(fx, company.Id, [(csharp.Id, 10)]);
        await MakePremiumAsync(fx, candidate.Candidate, clock.GetUtcNow().UtcDateTime.AddDays(30));

        var service = CreateService(fx, temp, clock);

        Assert.Equal(1, await service.NotifyForPublishedJobAsync(job.Id));
        Assert.Equal(0, await service.NotifyForPublishedJobAsync(job.Id));
        Assert.Equal(1, await fx.Db.Notifications.CountAsync(
            note => note.Kind == NotificationKinds.JobAlert && note.RelatedJobPostingId == job.Id));
    }

    [Fact]
    public async Task InactivePremiumCandidate_IsExcluded()
    {
        await using var fx = await TestFixture.CreateAsync();
        using var temp = new TempModelDirectory();
        var clock = new FakeTimeProvider(Start);
        var candidate = await MatchTestData.CreateCandidateAsync(fx, "inactive@example.com", ("C#", 3));
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var csharp = await MatchTestData.GetOrCreateSkillAsync(fx, "C#");
        var job = await MatchTestData.CreateJobAsync(fx, company.Id, [(csharp.Id, 10)]);
        await MakePremiumAsync(fx, candidate.Candidate, clock.GetUtcNow().UtcDateTime.AddDays(30));

        var user = await fx.Db.Users.SingleAsync(user => user.Id == candidate.Candidate.UserId);
        user.IsActive = false;
        await fx.Db.SaveChangesAsync();

        var created = await CreateService(fx, temp, clock).NotifyForPublishedJobAsync(job.Id);

        Assert.Equal(0, created);
        Assert.Equal(0, await fx.Db.Notifications.CountAsync());
    }

    [Fact]
    public async Task JobWithoutSkills_DoesNotNotify()
    {
        await using var fx = await TestFixture.CreateAsync();
        using var temp = new TempModelDirectory();
        var clock = new FakeTimeProvider(Start);
        var candidate = await MatchTestData.CreateCandidateAsync(fx, "no-skills@example.com", ("C#", 3));
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var job = await MatchTestData.CreateJobAsync(fx, company.Id, []);
        await MakePremiumAsync(fx, candidate.Candidate, clock.GetUtcNow().UtcDateTime.AddDays(30));

        var created = await CreateService(fx, temp, clock).NotifyForPublishedJobAsync(job.Id);

        Assert.Equal(0, created);
        Assert.Equal(0, await fx.Db.Notifications.CountAsync());
    }

    [Theory]
    [InlineData(CompanyStatus.Pending)]
    [InlineData(CompanyStatus.Rejected)]
    public async Task NonApprovedCompanyJob_DoesNotNotify(CompanyStatus companyStatus)
    {
        await using var fx = await TestFixture.CreateAsync();
        using var temp = new TempModelDirectory();
        var clock = new FakeTimeProvider(Start);
        await MatchTestData.CreateCandidateAsync(fx, "hidden@example.com", ("C#", 3));
        var company = await MatchTestData.CreateCompanyAsync(fx);
        company.Status = companyStatus;
        await fx.Db.SaveChangesAsync();
        var csharp = await MatchTestData.GetOrCreateSkillAsync(fx, "C#");
        var job = await MatchTestData.CreateJobAsync(fx, company.Id, [(csharp.Id, 10)]);

        var created = await CreateService(fx, temp, clock).NotifyForPublishedJobAsync(job.Id);

        Assert.Equal(0, created);
        Assert.Equal(0, await fx.Db.Notifications.CountAsync());
    }

    [Fact]
    public async Task GetAlerts_ExcludesNonApprovedCompanyJobs_KeepsLegacyNullJobAlerts()
    {
        await using var fx = await TestFixture.CreateAsync();
        using var temp = new TempModelDirectory();
        var clock = new FakeTimeProvider(Start);
        var me = await MatchTestData.CreateCandidateAsync(fx, "feed-filter@example.com");

        var approvedCompany = await MatchTestData.CreateCompanyAsync(fx);
        var pendingCompany = await MatchTestData.CreateCompanyAsync(fx);
        pendingCompany.Status = CompanyStatus.Pending;
        var rejectedCompany = await MatchTestData.CreateCompanyAsync(fx);
        rejectedCompany.Status = CompanyStatus.Rejected;
        await fx.Db.SaveChangesAsync();

        var csharp = await MatchTestData.GetOrCreateSkillAsync(fx, "C#");
        var approvedJob = await MatchTestData.CreateJobAsync(fx, approvedCompany.Id, [(csharp.Id, 10)], title: "Open job");
        var pendingJob = await MatchTestData.CreateJobAsync(fx, pendingCompany.Id, [(csharp.Id, 10)], title: "Pending job");
        var rejectedJob = await MatchTestData.CreateJobAsync(fx, rejectedCompany.Id, [(csharp.Id, 10)], title: "Rejected job");

        fx.Db.Notifications.AddRange(
            new Notification
            {
                UserId = me.Candidate.UserId,
                Kind = NotificationKinds.JobAlert,
                RelatedJobPostingId = approvedJob.Id,
                Title = "Approved alert",
                CreatedAt = Start.UtcDateTime.AddMinutes(3)
            },
            new Notification
            {
                UserId = me.Candidate.UserId,
                Kind = NotificationKinds.JobAlert,
                RelatedJobPostingId = pendingJob.Id,
                Title = "Pending alert",
                CreatedAt = Start.UtcDateTime.AddMinutes(2)
            },
            new Notification
            {
                UserId = me.Candidate.UserId,
                Kind = NotificationKinds.JobAlert,
                RelatedJobPostingId = rejectedJob.Id,
                Title = "Rejected alert",
                CreatedAt = Start.UtcDateTime.AddMinutes(1)
            },
            new Notification
            {
                UserId = me.Candidate.UserId,
                Kind = NotificationKinds.JobAlert,
                Title = "Legacy alert",
                CreatedAt = Start.UtcDateTime
            });
        await fx.Db.SaveChangesAsync();

        var service = CreateService(fx, temp, clock);
        var first = await service.GetAlertsAsync(me.Candidate.UserId, 1, 1);
        var second = await service.GetAlertsAsync(me.Candidate.UserId, 2, 1);

        Assert.True(first.Success, string.Join("; ", first.Errors));
        Assert.Equal(2, first.Data!.TotalCount);
        Assert.Equal(2, first.Data.UnreadCount);
        Assert.Equal("Approved alert", Assert.Single(first.Data.Alerts).Title);
        Assert.True(second.Success, string.Join("; ", second.Errors));
        Assert.Equal("Legacy alert", Assert.Single(second.Data!.Alerts).Title);
    }

    [Fact]
    public async Task GetAlerts_ReturnsOnlyCallersJobAlertNotifications_NewestFirst()
    {
        await using var fx = await TestFixture.CreateAsync();
        using var temp = new TempModelDirectory();
        var clock = new FakeTimeProvider(Start);
        var me = await MatchTestData.CreateCandidateAsync(fx, "me@example.com");
        var other = await MatchTestData.CreateCandidateAsync(fx, "other@example.com");
        await MakePremiumAsync(fx, me.Candidate, clock.GetUtcNow().UtcDateTime.AddDays(30));
        await MakePremiumAsync(fx, other.Candidate, clock.GetUtcNow().UtcDateTime.AddDays(30));

        fx.Db.Notifications.AddRange(
            new Notification
            {
                UserId = me.Candidate.UserId,
                Title = "Older alert",
                Kind = NotificationKinds.JobAlert,
                CreatedAt = clock.GetUtcNow().UtcDateTime.AddHours(-2)
            },
            new Notification
            {
                UserId = me.Candidate.UserId,
                Title = "Newer alert",
                Kind = NotificationKinds.JobAlert,
                CreatedAt = clock.GetUtcNow().UtcDateTime.AddHours(-1)
            },
            new Notification
            {
                UserId = me.Candidate.UserId,
                Title = "Employer message",
                CreatedAt = clock.GetUtcNow().UtcDateTime
            },
            new Notification
            {
                UserId = other.Candidate.UserId,
                Title = "Other candidate alert",
                Kind = NotificationKinds.JobAlert
            });
        await fx.Db.SaveChangesAsync();

        var result = await CreateService(fx, temp, clock).GetAlertsAsync(me.Candidate.UserId, 1, 20);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        var feed = result.Data!;
        Assert.Equal(2, feed.Alerts.Count);
        Assert.Equal("Newer alert", feed.Alerts[0].Title);
        Assert.Equal("Older alert", feed.Alerts[1].Title);
        Assert.Equal(2, feed.UnreadCount);
        Assert.DoesNotContain(feed.Alerts, alert => alert.Title == "Employer message");
        Assert.DoesNotContain(feed.Alerts, alert => alert.Title == "Other candidate alert");
    }

    [Fact]
    public async Task GetAlerts_PagesWithoutOverlap_AndCountsAllUnread()
    {
        await using var fx = await TestFixture.CreateAsync();
        using var temp = new TempModelDirectory();
        var clock = new FakeTimeProvider(Start);
        var me = await MatchTestData.CreateCandidateAsync(fx, "paged-alerts@example.com");
        for (var index = 0; index < 3; index++)
        {
            fx.Db.Notifications.Add(new Notification
            {
                UserId = me.Candidate.UserId,
                Title = $"Alert {index}",
                Kind = NotificationKinds.JobAlert,
                IsRead = index > 0,
                CreatedAt = Start.UtcDateTime.AddMinutes(index)
            });
        }
        await fx.Db.SaveChangesAsync();

        var service = CreateService(fx, temp, clock);
        var first = await service.GetAlertsAsync(me.Candidate.UserId, 1, 2);
        var second = await service.GetAlertsAsync(me.Candidate.UserId, 2, 2);

        Assert.True(first.Success, string.Join("; ", first.Errors));
        Assert.Equal(3, first.Data!.TotalCount);
        Assert.Equal(2, first.Data.TotalPages);
        Assert.Equal(1, first.Data.UnreadCount);
        var secondAlert = Assert.Single(second.Data!.Alerts);
        Assert.DoesNotContain(first.Data.Alerts, alert => alert.Id == secondAlert.Id);
    }

    [Fact]
    public async Task MarkAllRead_AffectsOnlyTheCallersJobAlerts()
    {
        await using var fx = await TestFixture.CreateAsync();
        using var temp = new TempModelDirectory();
        var clock = new FakeTimeProvider(Start);
        var me = await MatchTestData.CreateCandidateAsync(fx, "me@example.com");
        var other = await MatchTestData.CreateCandidateAsync(fx, "other@example.com");
        await MakePremiumAsync(fx, me.Candidate, clock.GetUtcNow().UtcDateTime.AddDays(30));
        await MakePremiumAsync(fx, other.Candidate, clock.GetUtcNow().UtcDateTime.AddDays(30));

        var myAlert = new Notification
        {
            UserId = me.Candidate.UserId,
            Title = "My alert",
            Kind = NotificationKinds.JobAlert
        };
        var myMessage = new Notification { UserId = me.Candidate.UserId, Title = "My message" };
        var otherAlert = new Notification
        {
            UserId = other.Candidate.UserId,
            Title = "Other alert",
            Kind = NotificationKinds.JobAlert
        };
        fx.Db.Notifications.AddRange(myAlert, myMessage, otherAlert);
        await fx.Db.SaveChangesAsync();

        var service = CreateService(fx, temp, clock);
        var result = await service.MarkAllReadAsync(me.Candidate.UserId);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal(1, result.Data);
        fx.Db.ChangeTracker.Clear();
        Assert.True(await fx.Db.Notifications.Where(note => note.Id == myAlert.Id).Select(note => note.IsRead).SingleAsync());
        Assert.False(await fx.Db.Notifications.Where(note => note.Id == myMessage.Id).Select(note => note.IsRead).SingleAsync());
        Assert.False(await fx.Db.Notifications.Where(note => note.Id == otherAlert.Id).Select(note => note.IsRead).SingleAsync());
    }

    [Fact]
    public async Task FreeCandidate_SeesExistingAlerts()
    {
        await using var fx = await TestFixture.CreateAsync();
        using var temp = new TempModelDirectory();
        var clock = new FakeTimeProvider(Start);
        var candidate = await MatchTestData.CreateCandidateAsync(fx, "free@example.com");

        fx.Db.Notifications.Add(new Notification
        {
            UserId = candidate.Candidate.UserId,
            Title = "Old alert",
            Kind = NotificationKinds.JobAlert
        });
        await fx.Db.SaveChangesAsync();

        var result = await CreateService(fx, temp, clock).GetAlertsAsync(candidate.Candidate.UserId, 1, 20);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        var alert = Assert.Single(result.Data!.Alerts);
        Assert.Equal("Old alert", alert.Title);
        Assert.Equal(1, result.Data.UnreadCount);
    }

    [Fact]
    public async Task ScoreExactlyAtThreshold_Notifies()
    {
        await using var fx = await TestFixture.CreateAsync();
        using var temp = new TempModelDirectory();
        var clock = new FakeTimeProvider(Start);
        var candidate = await MatchTestData.CreateCandidateAsync(fx, "boundary@example.com", ("C#", 3));
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var csharp = await MatchTestData.GetOrCreateSkillAsync(fx, "C#");
        var sql = await MatchTestData.GetOrCreateSkillAsync(fx, "SQL");
        var job = await MatchTestData.CreateJobAsync(
            fx, company.Id, [(csharp.Id, 10), (sql.Id, 10)]);
        await MakePremiumAsync(fx, candidate.Candidate, clock.GetUtcNow().UtcDateTime.AddDays(30));

        var created = await CreateService(fx, temp, clock, minMatchPercent: 50)
            .NotifyForPublishedJobAsync(job.Id);

        Assert.Equal(1, created);
        var alert = await fx.Db.Notifications.SingleAsync();
        Assert.Contains("50%", alert.Content);
    }

    [Fact]
    public async Task JobAlerts_AreNotReturnedInTheEmployerMessagesFeed()
    {
        await using var fx = await TestFixture.CreateAsync();
        using var temp = new TempModelDirectory();
        var clock = new FakeTimeProvider(Start);
        var candidate = await MatchTestData.CreateCandidateAsync(fx, "feed@example.com");
        await MakePremiumAsync(fx, candidate.Candidate, clock.GetUtcNow().UtcDateTime.AddDays(30));

        fx.Db.Notifications.AddRange(
            new Notification
            {
                UserId = candidate.Candidate.UserId,
                Title = "New matching job: Backend engineer",
                Kind = NotificationKinds.JobAlert
            },
            new Notification
            {
                UserId = candidate.Candidate.UserId,
                Title = "Employer message"
            });
        await fx.Db.SaveChangesAsync();

        var result = await new hotjob.Services.Candidate.CandidateService(
                fx.Db,
                new NotificationInboxService(
                    fx.Services.GetRequiredService<IServiceScopeFactory>(),
                    new RecordingBroadcaster()))
            .GetMyNotificationsAsync(candidate.Candidate.UserId, 1, 20);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        var message = Assert.Single(result.Data!.Items);
        Assert.Equal("Employer message", message.Title);
    }

    [Fact]
    public async Task MarkAllRead_Anonymous_Unauthorized()
    {
        await using var fx = await TestFixture.CreateAsync();
        using var temp = new TempModelDirectory();
        var clock = new FakeTimeProvider(Start);

        var result = await CreateService(fx, temp, clock).MarkAllReadAsync(null);

        Assert.False(result.Success);
        Assert.Equal(ServiceErrorType.Unauthorized, result.ErrorType);
    }

    [Fact]
    public async Task DisabledCandidate_GetsNoAlert_EnabledCandidateStillDoes()
    {
        await using var fx = await TestFixture.CreateAsync();
        using var temp = new TempModelDirectory();
        var clock = new FakeTimeProvider(Start);

        var enabled = await MatchTestData.CreateCandidateAsync(fx, "on@example.com", ("C#", 3), ("SQL", 3));
        var disabled = await MatchTestData.CreateCandidateAsync(fx, "off@example.com", ("C#", 3), ("SQL", 3));
        disabled.Candidate.JobAlertsEnabled = false;
        await fx.Db.SaveChangesAsync();
        fx.Db.ChangeTracker.Clear();

        var company = await MatchTestData.CreateCompanyAsync(fx);
        var csharp = await MatchTestData.GetOrCreateSkillAsync(fx, "C#");
        var sql = await MatchTestData.GetOrCreateSkillAsync(fx, "SQL");
        var job = await MatchTestData.CreateJobAsync(
            fx, company.Id, [(csharp.Id, 10), (sql.Id, 10)], title: "Backend engineer");
        fx.Db.ChangeTracker.Clear();

        var created = await CreateService(fx, temp, clock).NotifyForPublishedJobAsync(job.Id);

        Assert.Equal(1, created);
        var alert = Assert.Single(await fx.Db.Notifications.AsNoTracking().ToListAsync());
        Assert.Equal(enabled.Candidate.UserId, alert.UserId);
    }

    [Fact]
    public async Task NewCandidate_ExplicitFalse_IsPersistedDespiteDatabaseDefault()
    {
        await using var fx = await TestFixture.CreateAsync();
        var user = await fx.SeedUserAsync("explicit-off@example.com");
        var candidate = new Candidate { UserId = user.Id, FullName = "Off", JobAlertsEnabled = false };
        fx.Db.Candidates.Add(candidate);
        await fx.Db.SaveChangesAsync();
        fx.Db.ChangeTracker.Clear();

        var stored = await fx.Db.Candidates.AsNoTracking().SingleAsync(row => row.Id == candidate.Id);
        Assert.False(stored.JobAlertsEnabled);
    }

    [Fact]
    public async Task SetJobAlertsEnabled_Persists_AndReEnabledCandidateGetsAlerts()
    {
        await using var fx = await TestFixture.CreateAsync();
        using var temp = new TempModelDirectory();
        var clock = new FakeTimeProvider(Start);

        var (candidate, _) = await MatchTestData.CreateCandidateAsync(fx, "toggle@example.com", ("C#", 3), ("SQL", 3));
        var service = CreateService(fx, temp, clock);

        Assert.Equal(ServiceErrorType.Unauthorized, (await service.SetJobAlertsEnabledAsync(null, false)).ErrorType);
        Assert.Equal(ServiceErrorType.NotFound, (await service.SetJobAlertsEnabledAsync("no-such-user", false)).ErrorType);

        var off = await service.SetJobAlertsEnabledAsync(candidate.UserId, false);
        Assert.True(off.Success, string.Join("; ", off.Errors));
        Assert.False(off.Data);
        Assert.False((await service.GetJobAlertsEnabledAsync(candidate.UserId)).Data);
        Assert.False((await fx.Db.Candidates.AsNoTracking().SingleAsync(row => row.Id == candidate.Id)).JobAlertsEnabled);
        fx.Db.ChangeTracker.Clear();

        var company = await MatchTestData.CreateCompanyAsync(fx);
        var csharp = await MatchTestData.GetOrCreateSkillAsync(fx, "C#");
        var sql = await MatchTestData.GetOrCreateSkillAsync(fx, "SQL");
        var firstJob = await MatchTestData.CreateJobAsync(
            fx, company.Id, [(csharp.Id, 10), (sql.Id, 10)], title: "First role");
        Assert.Equal(0, await service.NotifyForPublishedJobAsync(firstJob.Id));

        var on = await service.SetJobAlertsEnabledAsync(candidate.UserId, true);
        Assert.True(on.Success, string.Join("; ", on.Errors));
        Assert.True((await service.GetJobAlertsEnabledAsync(candidate.UserId)).Data);
        fx.Db.ChangeTracker.Clear();

        var secondJob = await MatchTestData.CreateJobAsync(
            fx, company.Id, [(csharp.Id, 10), (sql.Id, 10)], title: "Second role");
        fx.Db.ChangeTracker.Clear();
        Assert.Equal(1, await service.NotifyForPublishedJobAsync(secondJob.Id));
    }
    [Fact]
    public async Task ScoreFailureForFirstCandidate_DoesNotSkipRemainingCandidates()
    {
        await using var fx = await TestFixture.CreateAsync();
        using var temp = new TempModelDirectory();
        var clock = new FakeTimeProvider(Start);

        var first = await MatchTestData.CreateCandidateAsync(fx, "first-candidate@example.com", ("C#", 3));
        var second = await MatchTestData.CreateCandidateAsync(fx, "second-candidate@example.com", ("C#", 3));
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var csharp = await MatchTestData.GetOrCreateSkillAsync(fx, "C#");
        var job = await MatchTestData.CreateJobAsync(
            fx, company.Id, [(csharp.Id, 10)], title: "Backend engineer");
        fx.Db.ChangeTracker.Clear();

        var scores = new ThrowOnceMatchScores();
        var created = await CreateService(fx, temp, clock, scores: scores)
            .NotifyForPublishedJobAsync(job.Id);

        Assert.Equal(1, created);
        Assert.NotNull(scores.FailedUserId);
        var alert = Assert.Single(await fx.Db.Notifications.AsNoTracking().ToListAsync());
        Assert.NotEqual(scores.FailedUserId, alert.UserId);
        Assert.Contains(alert.UserId, new[] { first.Candidate.UserId, second.Candidate.UserId });
    }

    [Fact]
    public async Task UnavailableScores_AreLoggedWithTheJob()
    {
        await using var fx = await TestFixture.CreateAsync();
        using var temp = new TempModelDirectory();
        var clock = new FakeTimeProvider(Start);

        await MatchTestData.CreateCandidateAsync(fx, "unavailable@example.com", ("C#", 3));
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var csharp = await MatchTestData.GetOrCreateSkillAsync(fx, "C#");
        var job = await MatchTestData.CreateJobAsync(
            fx, company.Id, [(csharp.Id, 10)], title: "Backend engineer");
        fx.Db.ChangeTracker.Clear();

        var logger = new CapturingLogger<JobAlertService>();
        var created = await CreateService(fx, temp, clock, scores: new FailMatchScores(), logger: logger)
            .NotifyForPublishedJobAsync(job.Id);

        Assert.Equal(0, created);
        Assert.Contains(logger.Entries, entry =>
            entry.Level == LogLevel.Warning
            && entry.Message.Contains(job.Id.ToString(), StringComparison.Ordinal));
        // Retryable failure: the sweep marker stays unset so the job is retried later.
        Assert.Null(await fx.Db.JobPostings.AsNoTracking()
            .Where(row => row.Id == job.Id)
            .Select(row => row.AlertsFanOutCompletedAt)
            .SingleAsync());
    }

    [Fact]
    public async Task PermanentScoreFailure_StillMarksFanOutComplete()
    {
        await using var fx = await TestFixture.CreateAsync();
        using var temp = new TempModelDirectory();
        var clock = new FakeTimeProvider(Start);

        await MatchTestData.CreateCandidateAsync(fx, "permanent-failure@example.com", ("C#", 3));
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var csharp = await MatchTestData.GetOrCreateSkillAsync(fx, "C#");
        var job = await MatchTestData.CreateJobAsync(
            fx, company.Id, [(csharp.Id, 10)], title: "Backend engineer");
        fx.Db.ChangeTracker.Clear();

        var created = await CreateService(
                fx, temp, clock,
                scores: new FailMatchScores(ServiceErrorType.Validation))
            .NotifyForPublishedJobAsync(job.Id);

        Assert.Equal(0, created);
        Assert.NotNull(await fx.Db.JobPostings.AsNoTracking()
            .Where(row => row.Id == job.Id)
            .Select(row => row.AlertsFanOutCompletedAt)
            .SingleAsync());
    }

    [Fact]
    public async Task FanOut_FifthConsecutiveFailure_DeadLettersTheJob()
    {
        var interceptor = new FailMatchScoreSaveInterceptor();
        await using var fx = await TestFixture.CreateAsync(services =>
        {
            services.AddDbContext<ApplicationDbContext>(
                options => options.AddInterceptors(interceptor));
            services.AddScoped<IJobAlertService>(sp => new JobAlertService(
                sp.GetRequiredService<ApplicationDbContext>(),
                new OkMatchScores(),
                Options.Create(new JobAlertsOptions { MinMatchPercent = 60 }),
                new FakeTimeProvider(Start),
                NullLogger<JobAlertService>.Instance));
        });
        using var temp = new TempModelDirectory();

        var candidate = await MatchTestData.CreateCandidateAsync(fx, "dead-letter@example.com", ("C#", 3));
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var csharp = await MatchTestData.GetOrCreateSkillAsync(fx, "C#");
        var job = await MatchTestData.CreateJobAsync(
            fx, company.Id, [(csharp.Id, 10)], title: "Backend engineer");
        interceptor.PoisonResumeId = await fx.Db.Resumes.AsNoTracking()
            .Where(resume => resume.CandidateId == candidate.Candidate.Id)
            .Select(resume => resume.Id)
            .SingleAsync();
        job.AlertsFanOutAttempts = 4;
        await fx.Db.SaveChangesAsync();
        fx.Db.ChangeTracker.Clear();
        interceptor.Arm();

        var created = await CreateService(fx, temp, new FakeTimeProvider(Start))
            .NotifyForPublishedJobAsync(job.Id);

        Assert.Equal(0, created);
        var stored = await fx.Db.JobPostings.AsNoTracking().SingleAsync(row => row.Id == job.Id);
        Assert.Equal(5, stored.AlertsFanOutAttempts);
        Assert.NotNull(stored.AlertsFanOutCompletedAt);
    }

    [Fact]
    public async Task GetAlerts_ExcludesClosedAndExpiredJobs()
    {
        await using var fx = await TestFixture.CreateAsync();
        using var temp = new TempModelDirectory();
        var clock = new FakeTimeProvider(Start);
        var me = await MatchTestData.CreateCandidateAsync(fx, "visibility@example.com");

        var approvedCompany = await MatchTestData.CreateCompanyAsync(fx);
        var csharp = await MatchTestData.GetOrCreateSkillAsync(fx, "C#");
        var openJob = await MatchTestData.CreateJobAsync(fx, approvedCompany.Id, [(csharp.Id, 10)], title: "Open job");
        var closedJob = await MatchTestData.CreateJobAsync(
            fx, approvedCompany.Id, [(csharp.Id, 10)], title: "Closed job", status: JobStatus.Closed);
        var expiredJob = await MatchTestData.CreateJobAsync(fx, approvedCompany.Id, [(csharp.Id, 10)], title: "Expired job");
        expiredJob.ExpiryDate = clock.GetUtcNow().UtcDateTime.AddMinutes(-1);
        await fx.Db.SaveChangesAsync();

        fx.Db.Notifications.AddRange(
            new Notification { UserId = me.Candidate.UserId, Kind = NotificationKinds.JobAlert, RelatedJobPostingId = openJob.Id, Title = "Open alert", CreatedAt = Start.UtcDateTime.AddMinutes(3) },
            new Notification { UserId = me.Candidate.UserId, Kind = NotificationKinds.JobAlert, RelatedJobPostingId = closedJob.Id, Title = "Closed alert", CreatedAt = Start.UtcDateTime.AddMinutes(2) },
            new Notification { UserId = me.Candidate.UserId, Kind = NotificationKinds.JobAlert, RelatedJobPostingId = expiredJob.Id, Title = "Expired alert", CreatedAt = Start.UtcDateTime.AddMinutes(1) });
        await fx.Db.SaveChangesAsync();

        var result = await CreateService(fx, temp, clock).GetAlertsAsync(me.Candidate.UserId, 1, 20);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal(1, result.Data!.TotalCount);
        Assert.Equal("Open alert", Assert.Single(result.Data.Alerts).Title);
    }

    [Fact]
    public async Task InactiveAccount_AlertReadsAndWritesAreUnauthorized()
    {
        await using var fx = await TestFixture.CreateAsync();
        using var temp = new TempModelDirectory();
        var clock = new FakeTimeProvider(Start);
        var candidate = await MatchTestData.CreateCandidateAsync(fx, "inactive-read@example.com");
        candidate.Candidate.JobAlertsEnabled = false;
        var user = await fx.Db.Users.SingleAsync(row => row.Id == candidate.Candidate.UserId);
        user.IsActive = false;
        fx.Db.Notifications.Add(new Notification
        {
            UserId = candidate.Candidate.UserId,
            Kind = NotificationKinds.JobAlert,
            Title = "Still raised",
            CreatedAt = Start.UtcDateTime
        });
        await fx.Db.SaveChangesAsync();
        fx.Db.ChangeTracker.Clear();

        var service = CreateService(fx, temp, clock);

        Assert.Equal(ServiceErrorType.Unauthorized,
            (await service.GetAlertsAsync(candidate.Candidate.UserId, 1, 20)).ErrorType);
        Assert.Equal(ServiceErrorType.Unauthorized,
            (await service.GetJobAlertsEnabledAsync(candidate.Candidate.UserId)).ErrorType);
        Assert.Equal(ServiceErrorType.Unauthorized,
            (await service.SetJobAlertsEnabledAsync(candidate.Candidate.UserId, true)).ErrorType);
        Assert.Equal(ServiceErrorType.Unauthorized,
            (await service.MarkAllReadAsync(candidate.Candidate.UserId)).ErrorType);

        Assert.False(await fx.Db.Notifications.AsNoTracking().Select(row => row.IsRead).SingleAsync());
        Assert.False(await fx.Db.Candidates.AsNoTracking().Select(row => row.JobAlertsEnabled).SingleAsync());
    }

    [Fact]
    public async Task MarkAllRead_DoesNotCountOrConsumeHiddenAlerts()
    {
        await using var fx = await TestFixture.CreateAsync();
        using var temp = new TempModelDirectory();
        var clock = new FakeTimeProvider(Start);
        var me = await MatchTestData.CreateCandidateAsync(fx, "mark-visible@example.com");

        var approvedCompany = await MatchTestData.CreateCompanyAsync(fx);
        var pendingCompany = await MatchTestData.CreateCompanyAsync(fx);
        pendingCompany.Status = CompanyStatus.Pending;
        await fx.Db.SaveChangesAsync();

        var csharp = await MatchTestData.GetOrCreateSkillAsync(fx, "C#");
        var visibleJob = await MatchTestData.CreateJobAsync(fx, approvedCompany.Id, [(csharp.Id, 10)], title: "Open job");
        var hiddenJob = await MatchTestData.CreateJobAsync(fx, pendingCompany.Id, [(csharp.Id, 10)], title: "Hidden job");

        var visible = new Notification { UserId = me.Candidate.UserId, Kind = NotificationKinds.JobAlert, RelatedJobPostingId = visibleJob.Id, Title = "Visible alert" };
        var hidden = new Notification { UserId = me.Candidate.UserId, Kind = NotificationKinds.JobAlert, RelatedJobPostingId = hiddenJob.Id, Title = "Hidden alert" };
        fx.Db.Notifications.AddRange(visible, hidden);
        await fx.Db.SaveChangesAsync();
        fx.Db.ChangeTracker.Clear();

        var result = await CreateService(fx, temp, clock).MarkAllReadAsync(me.Candidate.UserId);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal(1, result.Data);
        Assert.True(await fx.Db.Notifications.AsNoTracking().Where(row => row.Id == visible.Id).Select(row => row.IsRead).SingleAsync());
        Assert.False(await fx.Db.Notifications.AsNoTracking().Where(row => row.Id == hidden.Id).Select(row => row.IsRead).SingleAsync());
    }

    [Fact]
    public async Task LongTitleWithEmojiAcrossTheCut_StoresNoLoneSurrogate()
    {
        await using var fx = await TestFixture.CreateAsync();
        using var temp = new TempModelDirectory();
        var clock = new FakeTimeProvider(Start);

        await MatchTestData.CreateCandidateAsync(fx, "emoji@example.com", ("C#", 3));
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var csharp = await MatchTestData.GetOrCreateSkillAsync(fx, "C#");
        var title = new string('a', 179) + "\U0001F600" + new string('b', 20);
        var job = await MatchTestData.CreateJobAsync(
            fx, company.Id, [(csharp.Id, 10)], title: title);
        fx.Db.ChangeTracker.Clear();

        var created = await CreateService(fx, temp, clock).NotifyForPublishedJobAsync(job.Id);

        Assert.Equal(1, created);
        var alert = await fx.Db.Notifications.AsNoTracking().SingleAsync();
        Assert.True(alert.Title.Length <= 200);
        for (var i = 0; i < alert.Title.Length; i++)
        {
            if (char.IsHighSurrogate(alert.Title[i]))
            {
                Assert.True(i + 1 < alert.Title.Length && char.IsLowSurrogate(alert.Title[i + 1]),
                    "Title ends with a lone high surrogate.");
            }
            else if (char.IsLowSurrogate(alert.Title[i]))
            {
                Assert.True(i > 0 && char.IsHighSurrogate(alert.Title[i - 1]),
                    "Title contains a lone low surrogate.");
            }
        }
    }

    private sealed class ThrowOnceMatchScores : IMatchScoreService
    {
        private int calls;

        public string? FailedUserId { get; private set; }

        public Task<ServiceResult<MatchScoreDto>> GetAsync(
            string? userId, int jobId, int? resumeId = null, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                FailedUserId = userId;
                throw new InvalidOperationException("score backend down");
            }

            return Task.FromResult(ServiceResult<MatchScoreDto>.Ok(
                new MatchScoreDto(true, jobId, resumeId ?? 0, 100, "test", null, null)));
        }

        public Task<ServiceResult<MatchScoreDto>> EnsureCoverageAsync(
            int candidateId, int jobId, int resumeId, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task<ServiceResult<IReadOnlyDictionary<int, double>>> GetStoredForJobsAsync(
            string? userId, IReadOnlyList<int> jobIds, CancellationToken cancellationToken = default) =>
            Task.FromResult(ServiceResult<IReadOnlyDictionary<int, double>>.Ok(new Dictionary<int, double>()));

        public Task<ServiceResult<AdvancedMatchScoreDto>> GetAdvancedAsync(
            string? userId, int jobId, int resumeId, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task<ServiceResult<MatchTrainingResultDto>> TrainAsync(
            string? trainedByUserId, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();
    }

    private sealed class FailMatchScores(ServiceErrorType errorType = ServiceErrorType.Conflict) : IMatchScoreService
    {
        public Task<ServiceResult<MatchScoreDto>> GetAsync(
            string? userId, int jobId, int? resumeId = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(ServiceResult<MatchScoreDto>.Fail(
                errorType, "score unavailable"));

        public Task<ServiceResult<MatchScoreDto>> EnsureCoverageAsync(
            int candidateId, int jobId, int resumeId, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task<ServiceResult<IReadOnlyDictionary<int, double>>> GetStoredForJobsAsync(
            string? userId, IReadOnlyList<int> jobIds, CancellationToken cancellationToken = default) =>
            Task.FromResult(ServiceResult<IReadOnlyDictionary<int, double>>.Ok(new Dictionary<int, double>()));

        public Task<ServiceResult<AdvancedMatchScoreDto>> GetAdvancedAsync(
            string? userId, int jobId, int resumeId, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task<ServiceResult<MatchTrainingResultDto>> TrainAsync(
            string? trainedByUserId, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();
    }


    [Fact]
    public async Task MatchScoreSaveFailureForOneCandidate_DoesNotPoisonRemainingCandidates_AndSweepRetriesIt()
    {
        var interceptor = new FailMatchScoreSaveInterceptor();
        var clock = new FakeTimeProvider(Start);
        await using var fx = await TestFixture.CreateAsync(services =>
        {
            services.AddDbContext<ApplicationDbContext>(
                options => options.AddInterceptors(interceptor));
            services.AddScoped<IJobAlertService>(sp => new JobAlertService(
                sp.GetRequiredService<ApplicationDbContext>(),
                new OkMatchScores(),
                Options.Create(new JobAlertsOptions { MinMatchPercent = 60 }),
                clock,
                NullLogger<JobAlertService>.Instance));
        });
        using var temp = new TempModelDirectory();

        var firstCandidate = await MatchTestData.CreateCandidateAsync(fx, "poison-first@example.com", ("C#", 3));
        var secondCandidate = await MatchTestData.CreateCandidateAsync(fx, "poison-second@example.com", ("C#", 3));
        // Fan-out enumerates candidates OrderBy(UserId): poison the first-enumerated
        // candidate deterministically, whatever order the provider would choose.
        var poisoned = string.CompareOrdinal(firstCandidate.Candidate.UserId, secondCandidate.Candidate.UserId) <= 0
            ? firstCandidate
            : secondCandidate;
        var healthy = poisoned.Candidate.Id == firstCandidate.Candidate.Id ? secondCandidate : firstCandidate;
        Assert.True(string.CompareOrdinal(poisoned.Candidate.UserId, healthy.Candidate.UserId) < 0);
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var csharp = await MatchTestData.GetOrCreateSkillAsync(fx, "C#");
        var job = await MatchTestData.CreateJobAsync(
            fx, company.Id, [(csharp.Id, 10)], title: "Backend engineer");
        interceptor.PoisonResumeId = await fx.Db.Resumes.AsNoTracking()
            .Where(resume => resume.CandidateId == poisoned.Candidate.Id)
            .Select(resume => resume.Id)
            .SingleAsync();
        fx.Db.ChangeTracker.Clear();
        interceptor.Arm();

        var created = await CreateService(fx, temp, clock).NotifyForPublishedJobAsync(job.Id);

        Assert.Equal(1, created);
        var alert = Assert.Single(await fx.Db.Notifications.AsNoTracking().ToListAsync());
        Assert.Equal(healthy.Candidate.UserId, alert.UserId);
        Assert.Equal(1, await fx.Db.MatchScores.AsNoTracking()
            .CountAsync(score => score.JobPostingId == job.Id));

        // Partial failure leaves the completion marker unset, so the sweep retries
        // the failed candidate (and only that one) on its next pass.
        Assert.Null(await fx.Db.JobPostings.AsNoTracking()
            .Where(row => row.Id == job.Id)
            .Select(row => row.AlertsFanOutCompletedAt)
            .SingleAsync());

        var sweep = new JobAlertFanOutSweepService(
            fx.Services.GetRequiredService<IServiceScopeFactory>(),
            clock,
            NullLogger<JobAlertFanOutSweepService>.Instance);
        Assert.Equal(1, await sweep.ReconcileOnceAsync());

        var allAlerts = await fx.Db.Notifications.AsNoTracking().ToListAsync();
        Assert.Equal(2, allAlerts.Count);
        Assert.Contains(allAlerts, row => row.UserId == poisoned.Candidate.UserId);
        Assert.Contains(allAlerts, row => row.UserId == healthy.Candidate.UserId);
        Assert.NotNull(await fx.Db.JobPostings.AsNoTracking()
            .Where(row => row.Id == job.Id)
            .Select(row => row.AlertsFanOutCompletedAt)
            .SingleAsync());
        Assert.Equal(0, await sweep.ReconcileOnceAsync());
        Assert.Equal(2, await fx.Db.Notifications.AsNoTracking().CountAsync());
    }

    [Fact]
    public async Task FanOutSweep_RerunsJobsWithoutCompletionMarker_ThenSkipsCompleted()
    {
        var clock = new FakeTimeProvider(Start);
        await using var fx = await TestFixture.CreateAsync(services =>
            services.AddScoped<IJobAlertService>(sp => new JobAlertService(
                sp.GetRequiredService<ApplicationDbContext>(),
                new OkMatchScores(),
                Options.Create(new JobAlertsOptions { MinMatchPercent = 60 }),
                clock,
                NullLogger<JobAlertService>.Instance)));
        var candidate = await MatchTestData.CreateCandidateAsync(fx, "swept@example.com", ("C#", 3));
        var company = await MatchTestData.CreateCompanyAsync(fx);
        var csharp = await MatchTestData.GetOrCreateSkillAsync(fx, "C#");
        var job = await MatchTestData.CreateJobAsync(
            fx, company.Id, [(csharp.Id, 10)], title: "Backend engineer");
        fx.Db.ChangeTracker.Clear();

        var sweep = new JobAlertFanOutSweepService(
            fx.Services.GetRequiredService<IServiceScopeFactory>(),
            clock,
            NullLogger<JobAlertFanOutSweepService>.Instance);

        Assert.Equal(1, await sweep.ReconcileOnceAsync());
        var alert = Assert.Single(await fx.Db.Notifications.AsNoTracking().ToListAsync());
        Assert.Equal(candidate.Candidate.UserId, alert.UserId);
        Assert.NotNull(await fx.Db.JobPostings.AsNoTracking()
            .Where(row => row.Id == job.Id)
            .Select(row => row.AlertsFanOutCompletedAt)
            .SingleAsync());

        Assert.Equal(0, await sweep.ReconcileOnceAsync());
        Assert.Equal(1, await fx.Db.Notifications.AsNoTracking().CountAsync());
    }


    [Fact]
    public async Task FanOutSweep_SkipsJobsWhoseCompanyIsNotApproved_UntilReactivated()
    {
        var clock = new FakeTimeProvider(Start);
        await using var fx = await TestFixture.CreateAsync(services =>
            services.AddScoped<IJobAlertService>(sp => new JobAlertService(
                sp.GetRequiredService<ApplicationDbContext>(),
                new OkMatchScores(),
                Options.Create(new JobAlertsOptions { MinMatchPercent = 60 }),
                clock,
                NullLogger<JobAlertService>.Instance)));
        var candidate = await MatchTestData.CreateCandidateAsync(fx, "sweep-hidden@example.com", ("C#", 3));
        var company = await MatchTestData.CreateCompanyAsync(fx);
        company.Status = CompanyStatus.Pending;
        await fx.Db.SaveChangesAsync();
        var csharp = await MatchTestData.GetOrCreateSkillAsync(fx, "C#");
        var job = await MatchTestData.CreateJobAsync(
            fx, company.Id, [(csharp.Id, 10)], title: "Backend engineer");
        fx.Db.ChangeTracker.Clear();

        var sweep = new JobAlertFanOutSweepService(
            fx.Services.GetRequiredService<IServiceScopeFactory>(),
            clock,
            NullLogger<JobAlertFanOutSweepService>.Instance);

        Assert.Equal(0, await sweep.ReconcileOnceAsync());
        Assert.Equal(0, await fx.Db.Notifications.AsNoTracking().CountAsync());
        Assert.Null(await fx.Db.JobPostings.AsNoTracking()
            .Where(row => row.Id == job.Id)
            .Select(row => row.AlertsFanOutCompletedAt)
            .SingleAsync());

        var trackedCompany = await fx.Db.CompanyProfiles.SingleAsync(row => row.Id == company.Id);
        trackedCompany.Status = CompanyStatus.Approved;
        await fx.Db.SaveChangesAsync();
        fx.Db.ChangeTracker.Clear();

        Assert.Equal(1, await sweep.ReconcileOnceAsync());
        var alert = Assert.Single(await fx.Db.Notifications.AsNoTracking().ToListAsync());
        Assert.Equal(candidate.Candidate.UserId, alert.UserId);
    }

    private sealed class OkMatchScores : IMatchScoreService
    {
        public Task<ServiceResult<MatchScoreDto>> GetAsync(
            string? userId, int jobId, int? resumeId = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(ServiceResult<MatchScoreDto>.Ok(
                new MatchScoreDto(true, jobId, resumeId ?? 0, 100, "test", null, null)));

        public Task<ServiceResult<MatchScoreDto>> EnsureCoverageAsync(
            int candidateId, int jobId, int resumeId, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task<ServiceResult<IReadOnlyDictionary<int, double>>> GetStoredForJobsAsync(
            string? userId, IReadOnlyList<int> jobIds, CancellationToken cancellationToken = default) =>
            Task.FromResult(ServiceResult<IReadOnlyDictionary<int, double>>.Ok(new Dictionary<int, double>()));

        public Task<ServiceResult<AdvancedMatchScoreDto>> GetAdvancedAsync(
            string? userId, int jobId, int resumeId, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task<ServiceResult<MatchTrainingResultDto>> TrainAsync(
            string? trainedByUserId, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();
    }

    private sealed class FailMatchScoreSaveInterceptor : SaveChangesInterceptor
    {
        private int armed;

        public int PoisonResumeId { get; set; } = -1;

        public void Arm() => Interlocked.Exchange(ref armed, 1);

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            // Fails every save attempt that includes the poisoned resume's staged
            // MatchScore: without tracker clearing that entry would poison all
            // later candidates' saves in the same fan-out.
            if (Volatile.Read(ref armed) == 1
                && eventData.Context!.ChangeTracker.Entries<MatchScore>()
                    .Any(entry => entry.State == EntityState.Added && entry.Entity.ResumeId == PoisonResumeId))
            {
                throw new DbUpdateException("Simulated match-score save failure.");
            }

            return ValueTask.FromResult(result);
        }
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception), exception));
    }
}
