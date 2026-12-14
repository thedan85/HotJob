using System.Data.Common;
using System.Text.Json;
using hotjob.Data;
using hotjob.DTOs.Employer;
using hotjob.Models;
using hotjob.Models.Application;
using hotjob.Models.Job;
using hotjob.Models.Resume;
using hotjob.Models.Users;
using hotjob.Repositories.Employer;
using hotjob.Services.Common;
using hotjob.Services.Employer;
using hotjob.Services.Notifications;
using hotjob.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace hotjob.Tests.NotificationTests;

/// <summary>
/// Interview events: revision-guarded updates/cancellations, one transaction per
/// event, active-recipient filtering and post-commit realtime pushes.
/// </summary>
public sealed class InterviewNotificationTests
{
    private static readonly DateTimeOffset Clock = new(2026, 11, 29, 9, 0, 0, TimeSpan.Zero);
    private static readonly DateTime InterviewDate = new(2026, 12, 1, 9, 30, 0, DateTimeKind.Utc);

    private static string NamedConnection() =>
        $"Data Source=interview-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";

    private static InterviewService Interviews(
        TestFixture fx, TimeProvider clock, INotificationBroadcaster? broadcaster = null) =>
        new(new ApplicantRepository(fx.Db), clock, NullLogger<InterviewService>.Instance, broadcaster);

    private static CreateInterviewRequest ScheduleRequest() => new()
    {
        Round = 4,
        InterviewDate = InterviewDate,
        LocationOrLink = "  https://meet.example/room  ",
        InterviewType = InterviewType.Onsite,
        Notes = "  bring portfolio  "
    };

    [Fact]
    public async Task CreateAsync_UnspecifiedTimestamp_IsValidationError()
    {
        await using var fx = await TestFixture.CreateAsync();
        var company = await SeedCompanyAsync(fx);
        var hr = await SeedEmployerAsync(fx, company.Id);
        var job = await SeedJobAsync(fx, company.Id);
        var (candidateUserId, candidateId) = await SeedCandidateAsync(fx);
        var (applicationId, _) = await SeedApplicationAsync(fx, job.Id, candidateId);
        Detach(fx);

        var request = ScheduleRequest();
        request.InterviewDate = new DateTime(2026, 12, 1, 16, 30, 0, DateTimeKind.Unspecified);

        var result = await Interviews(fx, new FakeTimeProvider(Clock)).CreateAsync(hr, applicationId, request);

        Assert.False(result.Success);
        Assert.Equal(ServiceErrorType.Validation, result.ErrorType);
        Assert.False(await fx.Db.Interviews.AsNoTracking().AnyAsync());
    }

    private static async Task<CompanyProfile> SeedCompanyAsync(TestFixture fx, string title = "Status Co")
    {
        var company = new CompanyProfile { CompanyName = title, Status = CompanyStatus.Approved };
        fx.Db.CompanyProfiles.Add(company);
        await fx.Db.SaveChangesAsync();
        return company;
    }

    private static async Task<string> SeedEmployerAsync(TestFixture fx, int companyId)
    {
        var user = await fx.SeedUserAsync($"hr-{Guid.NewGuid():N}@example.com", "Str0ng!Pass1", AppRoles.Employer);
        fx.Db.Employers.Add(new Employer
        {
            UserId = user.Id,
            CompanyProfileId = companyId,
            FullName = "HR",
            MembershipStatus = MembershipStatus.Active,
            IsOwner = true
        });
        await fx.Db.SaveChangesAsync();
        return user.Id;
    }

    private static async Task<JobPosting> SeedJobAsync(TestFixture fx, int companyId, string title = "Backend Engineer")
    {
        var job = new JobPosting
        {
            CompanyProfileId = companyId,
            Title = title,
            Description = "Build APIs.",
            Status = JobStatus.Published
        };
        fx.Db.JobPostings.Add(job);
        await fx.Db.SaveChangesAsync();
        return job;
    }

    private static async Task<(string UserId, int CandidateId)> SeedCandidateAsync(
        TestFixture fx, bool active = true)
    {
        var user = await fx.SeedUserAsync(
            $"candidate-{Guid.NewGuid():N}@example.com", "Str0ng!Pass1", AppRoles.Candidate);
        if (!active)
        {
            user.IsActive = false;
            await fx.UserManager.UpdateAsync(user);
        }
        var candidate = new Candidate { UserId = user.Id, FullName = "Candidate" };
        fx.Db.Candidates.Add(candidate);
        await fx.Db.SaveChangesAsync();
        return (user.Id, candidate.Id);
    }

    private static async Task<(int ApplicationId, string CandidateUserId)> SeedApplicationAsync(
        TestFixture fx, int jobId, int candidateId, ApplicationStatus status = ApplicationStatus.Pending)
    {
        var resume = new Resume { CandidateId = candidateId, Title = "CV", IsPrimary = true };
        fx.Db.Resumes.Add(resume);
        await fx.Db.SaveChangesAsync();
        var application = new Application
        {
            JobPostingId = jobId,
            ResumeId = resume.Id,
            CandidateId = candidateId,
            CurrentStatus = status,
            AppliedAt = Clock.UtcDateTime
        };
        fx.Db.Applications.Add(application);
        await fx.Db.SaveChangesAsync();
        var candidateUserId = await fx.Db.Candidates.AsNoTracking()
            .Where(c => c.Id == candidateId).Select(c => c.UserId).SingleAsync();
        return (application.Id, candidateUserId);
    }

    private static void Detach(TestFixture fx)
    {
        foreach (var entry in fx.Db.ChangeTracker.Entries().ToArray())
            entry.State = EntityState.Detached;
    }

    private static async Task<long> RevisionOf(TestFixture fx, int interviewId) =>
        await fx.Db.Interviews.AsNoTracking().Where(i => i.Id == interviewId)
            .Select(i => i.Revision).SingleAsync();

    private static async Task<(TestFixture Fx, string Owner, string CandidateUserId, int ApplicationId)> SeedAsync(
        string? connectionString = null,
        ApplicationStatus status = ApplicationStatus.Pending,
        bool active = true,
        string jobTitle = "Backend Engineer",
        TimeProvider? clock = null,
        INotificationBroadcaster? broadcaster = null)
    {
        var fx = await TestFixture.CreateAsync(sqliteConnectionString: connectionString ?? NamedConnection());
        var company = await SeedCompanyAsync(fx);
        var owner = await SeedEmployerAsync(fx, company.Id);
        var job = await SeedJobAsync(fx, company.Id, jobTitle);
        var (candidateUserId, candidateId) = await SeedCandidateAsync(fx, active);
        var (applicationId, _) = await SeedApplicationAsync(fx, job.Id, candidateId, status);
        Detach(fx);
        return (fx, owner, candidateUserId, applicationId);
    }

    private static async Task<int> ScheduleAsync(
        TestFixture fx, string owner, int applicationId, TimeProvider clock,
        INotificationBroadcaster? broadcaster = null)
    {
        var created = await Interviews(fx, clock, broadcaster).CreateAsync(owner, applicationId, ScheduleRequest());
        Assert.True(created.Success, string.Join("; ", created.Errors));
        return created.Data!.Id;
    }

    [Fact]
    public async Task Schedule_ContainsDetailsAndAutoAdvancesWithOneNotification()
    {
        var (fx, owner, candidateUserId, applicationId) = await SeedAsync(status: ApplicationStatus.Shortlisted);
        var clock = new FakeTimeProvider(Clock);
        var push = new RecordingBroadcaster();

        var created = await Interviews(fx, clock, push).CreateAsync(owner, applicationId, ScheduleRequest());

        Assert.True(created.Success, string.Join("; ", created.Errors));
        var stored = Assert.Single(fx.Db.Interviews.AsNoTracking());
        Assert.Equal(4, stored.Round);
        Assert.Equal(InterviewDate, stored.InterviewDate);
        Assert.Equal("https://meet.example/room", stored.LocationOrLink);
        Assert.Equal(InterviewType.Onsite, stored.InterviewType);
        Assert.Equal("bring portfolio", stored.Notes);
        Assert.Equal(InterviewStatus.Scheduled, stored.Status);
        Assert.Equal(0L, stored.Revision);
        Assert.Equal(ApplicationStatus.Interviewing,
            await fx.Db.Applications.AsNoTracking().Where(a => a.Id == applicationId)
                .Select(a => a.CurrentStatus).SingleAsync());
        var history = Assert.Single(fx.Db.ApplicationStatusHistories.AsNoTracking());
        Assert.Equal(applicationId, history.ApplicationId);
        Assert.Equal(ApplicationStatus.Interviewing, history.Status);
        Assert.Equal(Clock.UtcDateTime, history.ChangedAt);

        var scheduled = Assert.Single(fx.Db.Notifications.AsNoTracking(),
            note => note.Kind == NotificationKinds.InterviewScheduled);
        Assert.Equal(candidateUserId, scheduled.UserId);
        Assert.Equal("Interview scheduled", scheduled.Title);
        Assert.Equal(
            await fx.Db.Applications.AsNoTracking().Where(a => a.Id == applicationId)
                .Select(a => a.JobPostingId).SingleAsync(),
            scheduled.RelatedJobPostingId);
        Assert.Equal(Clock.UtcDateTime, scheduled.CreatedAt);
        Assert.False(scheduled.IsRead);
        Assert.Contains("Round 4", scheduled.Content!);
        Assert.Contains("Onsite", scheduled.Content!);
        Assert.Contains("2026-12-01 16:30 Vietnam time (UTC+7)", scheduled.Content!);
        Assert.Contains("https://meet.example/room", scheduled.Content!);
        Assert.Contains("bring portfolio", scheduled.Content!);
        Assert.Contains("Backend Engineer", scheduled.Content!);
        Assert.InRange(scheduled.Content!.Length, 1, 2000);
        Assert.Single(fx.Db.Notifications.AsNoTracking());
        Assert.Equal(new[] { candidateUserId }, push.UserIds);
        await fx.DisposeAsync();
    }

    [Fact]
    public async Task Create_UnspecifiedDate_IsValidationError()
    {
        var (fx, owner, _, applicationId) = await SeedAsync();
        var clock = new FakeTimeProvider(Clock);
        var unspecified = DateTime.SpecifyKind(InterviewDate, DateTimeKind.Unspecified);

        var created = await Interviews(fx, clock).CreateAsync(owner, applicationId, new CreateInterviewRequest
        {
            Round = 1,
            InterviewDate = unspecified,
            InterviewType = InterviewType.Online
        });

        Assert.False(created.Success);
        Assert.Equal(ServiceErrorType.Validation, created.ErrorType);
        Assert.Empty(fx.Db.Interviews.AsNoTracking());
        await fx.DisposeAsync();
    }

    [Fact]
    public async Task Create_LocalDate_StoredAsSameInstantInUtc()
    {
        var (fx, owner, _, applicationId) = await SeedAsync();
        var clock = new FakeTimeProvider(Clock);
        // 16:30 at +07 is the same instant as 09:30Z, whatever the server zone is.
        var local = new DateTimeOffset(2026, 12, 1, 16, 30, 0, TimeSpan.FromHours(7)).LocalDateTime;
        Assert.Equal(DateTimeKind.Local, local.Kind);

        var created = await Interviews(fx, clock).CreateAsync(owner, applicationId, new CreateInterviewRequest
        {
            Round = 1,
            InterviewDate = local,
            InterviewType = InterviewType.Online
        });

        Assert.True(created.Success, string.Join("; ", created.Errors));
        Assert.Equal(DateTimeKind.Utc, created.Data!.InterviewDate.Kind);
        Assert.Equal(InterviewDate.Ticks, created.Data!.InterviewDate.Ticks);
        Assert.Equal(InterviewDate.Ticks,
            Assert.Single(fx.Db.Interviews.AsNoTracking()).InterviewDate.Ticks);
        await fx.DisposeAsync();
    }

    [Theory]
    [InlineData("\"2026-12-01T16:30:00+07:00\"")]
    [InlineData("\"2026-12-01T05:30:00-04:00\"")]
    [InlineData("\"2026-12-01T09:30:00Z\"")]
    public async Task Create_ExplicitOffset_PreservesTheInstant(string jsonDate)
    {
        var (fx, owner, _, applicationId) = await SeedAsync();
        var date = JsonSerializer.Deserialize<DateTime>(jsonDate);

        var created = await Interviews(fx, new FakeTimeProvider(Clock))
            .CreateAsync(owner, applicationId, new CreateInterviewRequest
            {
                Round = 1,
                InterviewDate = date,
                InterviewType = InterviewType.Online
            });

        Assert.True(created.Success, string.Join("; ", created.Errors));
        Assert.Equal(InterviewDate, created.Data!.InterviewDate);
        Assert.Equal(InterviewDate.Ticks,
            Assert.Single(fx.Db.Interviews.AsNoTracking()).InterviewDate.Ticks);
        await fx.DisposeAsync();
    }

    [Fact]
    public async Task Create_UnspecifiedDate_IsRejectedBeforeFutureCheck()
    {
        var (fx, owner, _, applicationId) = await SeedAsync();
        var clock = new FakeTimeProvider(Clock);
        var service = Interviews(fx, clock);

        // Boundary: exactly "now" (UTC ticks) is not in the future.
        var atNow = await service.CreateAsync(owner, applicationId, new CreateInterviewRequest
        {
            Round = 1,
            InterviewDate = DateTime.SpecifyKind(Clock.UtcDateTime, DateTimeKind.Unspecified),
            InterviewType = InterviewType.Online
        });
        Assert.Equal(ServiceErrorType.Validation, atNow.ErrorType);

        var ahead = await service.CreateAsync(owner, applicationId, new CreateInterviewRequest
        {
            Round = 1,
            InterviewDate = DateTime.SpecifyKind(Clock.UtcDateTime.AddHours(3), DateTimeKind.Unspecified),
            InterviewType = InterviewType.Online
        });

        Assert.Equal(ServiceErrorType.Validation, ahead.ErrorType);
        Assert.Empty(fx.Db.Interviews.AsNoTracking());
        await fx.DisposeAsync();
    }

    [Fact]
    public async Task Update_UnspecifiedDate_IsValidationError()
    {
        var (fx, owner, _, applicationId) = await SeedAsync();
        var clock = new FakeTimeProvider(Clock);
        var service = Interviews(fx, clock);
        var interviewId = await ScheduleAsync(fx, owner, applicationId, clock);
        Detach(fx);
        var moved = DateTime.SpecifyKind(InterviewDate.AddDays(2), DateTimeKind.Unspecified);

        var updated = await service.UpdateAsync(owner, interviewId,
            new UpdateInterviewRequest { InterviewDate = moved });

        Assert.False(updated.Success);
        Assert.Equal(ServiceErrorType.Validation, updated.ErrorType);
        Assert.Equal(InterviewDate.Ticks,
            Assert.Single(fx.Db.Interviews.AsNoTracking()).InterviewDate.Ticks);
        await fx.DisposeAsync();
    }

    [Theory]
    [InlineData(ApplicationStatus.Pending)]
    [InlineData(ApplicationStatus.Viewed)]
    public async Task Schedule_PendingAndViewedAdvanceToInterviewing(ApplicationStatus status)
    {
        var (fx, owner, candidateUserId, applicationId) = await SeedAsync(status: status);
        var clock = new FakeTimeProvider(Clock);
        var push = new RecordingBroadcaster();

        var created = await Interviews(fx, clock, push).CreateAsync(owner, applicationId, ScheduleRequest());

        Assert.True(created.Success, string.Join("; ", created.Errors));
        Assert.Equal(ApplicationStatus.Interviewing, await fx.Db.Applications.AsNoTracking().Where(a => a.Id == applicationId)
            .Select(a => a.CurrentStatus).SingleAsync());
        var history = Assert.Single(fx.Db.ApplicationStatusHistories.AsNoTracking());
        Assert.Equal(ApplicationStatus.Interviewing, history.Status);
        var note = Assert.Single(fx.Db.Notifications.AsNoTracking());
        Assert.Equal(candidateUserId, note.UserId);
        Assert.Equal(
            await fx.Db.Applications.AsNoTracking().Where(a => a.Id == applicationId)
                .Select(a => a.JobPostingId).SingleAsync(),
            note.RelatedJobPostingId);
        Assert.Single(push.UserIds);
        await fx.DisposeAsync();
    }

    [Theory]
    [InlineData(ApplicationStatus.Offered)]
    [InlineData(ApplicationStatus.Rejected)]
    [InlineData(ApplicationStatus.Withdrawn)]
    public async Task Schedule_TerminalApplicationsFail(ApplicationStatus status)
    {
        var (fx, owner, _, applicationId) = await SeedAsync(status: status);
        var push = new RecordingBroadcaster();

        var result = await Interviews(fx, new FakeTimeProvider(Clock), push)
            .CreateAsync(owner, applicationId, ScheduleRequest());

        Assert.Equal(ServiceErrorType.Conflict, result.ErrorType);
        Assert.Empty(fx.Db.Interviews.AsNoTracking());
        Assert.Empty(fx.Db.ApplicationStatusHistories.AsNoTracking());
        Assert.Empty(fx.Db.Notifications.AsNoTracking());
        Assert.Empty(push.UserIds);
        await fx.DisposeAsync();
    }

    [Fact]
    public async Task IdenticalNormalizedUpdate_IsSilent()
    {
        var (fx, owner, _, applicationId) = await SeedAsync();
        var clock = new FakeTimeProvider(Clock);
        var push = new RecordingBroadcaster();
        var interviewId = await ScheduleAsync(fx, owner, applicationId, clock, push);
        var before = await RevisionOf(fx, interviewId);

        var updated = await Interviews(fx, clock, push).UpdateAsync(owner, interviewId,
            new UpdateInterviewRequest
            {
                Round = 4,
                InterviewDate = new DateTimeOffset(InterviewDate).UtcDateTime,
                LocationOrLink = " https://meet.example/room ",
                InterviewType = InterviewType.Onsite,
                Notes = " bring portfolio ",
                Status = InterviewStatus.Scheduled
            });

        Assert.True(updated.Success, string.Join("; ", updated.Errors));
        Assert.Equal(before, await RevisionOf(fx, interviewId));
        Assert.Single(fx.Db.Notifications.AsNoTracking());
        Assert.Single(push.UserIds);
        await fx.DisposeAsync();
    }

    [Fact]
    public async Task RealUpdate_AdvancesRevisionAndNotifiesOnce()
    {
        var (fx, owner, candidateUserId, applicationId) = await SeedAsync();
        var clock = new FakeTimeProvider(Clock);
        var push = new RecordingBroadcaster();
        var interviewId = await ScheduleAsync(fx, owner, applicationId, clock, push);
        fx.Db.Notifications.RemoveRange(fx.Db.Notifications);
        await fx.Db.SaveChangesAsync();
        push.UserIds.Clear();
        Detach(fx);
        var nextDate = InterviewDate.AddDays(1);

        var updated = await Interviews(fx, clock, push).UpdateAsync(owner, interviewId,
            new UpdateInterviewRequest
            {
                Round = 7,
                InterviewDate = nextDate,
                LocationOrLink = "  Room 9  ",
                InterviewType = InterviewType.Phone,
                Notes = "  new notes  "
            });

        Assert.True(updated.Success, string.Join("; ", updated.Errors));
        Assert.Equal(1L, await RevisionOf(fx, interviewId));
        var stored = await fx.Db.Interviews.AsNoTracking().SingleAsync();
        Assert.Equal(7, stored.Round);
        Assert.Equal(nextDate, stored.InterviewDate);
        Assert.Equal("Room 9", stored.LocationOrLink);
        Assert.Equal(InterviewType.Phone, stored.InterviewType);
        Assert.Equal("new notes", stored.Notes);
        Assert.Equal(InterviewStatus.Scheduled, stored.Status);
        var note = Assert.Single(fx.Db.Notifications.AsNoTracking());
        Assert.Equal(NotificationKinds.InterviewUpdated, note.Kind);
        Assert.Equal(candidateUserId, note.UserId);
        Assert.Equal("Interview updated", note.Title);
        Assert.Equal(
            await fx.Db.Applications.AsNoTracking().Where(a => a.Id == applicationId)
                .Select(a => a.JobPostingId).SingleAsync(),
            note.RelatedJobPostingId);
        Assert.Contains("Round 7", note.Content!);
        Assert.Contains("Phone", note.Content!);
        Assert.Contains("Room 9", note.Content!);
        Assert.Contains("new notes", note.Content!);
        Assert.Contains("2026-12-02 16:30 Vietnam time (UTC+7)", note.Content!);
        Assert.Equal(new[] { candidateUserId }, push.UserIds);
        await fx.DisposeAsync();
    }

    [Fact]
    public async Task CancelViaEitherEndpoint_UsesCancelledKindOnce()
    {
        var (fx, owner, _, applicationId) = await SeedAsync();
        var clock = new FakeTimeProvider(Clock);
        var push = new RecordingBroadcaster();
        var firstId = await ScheduleAsync(fx, owner, applicationId, clock, push);
        // L35: a second interview for the same application needs a different round and time.
        var secondRequest = ScheduleRequest();
        secondRequest.Round = 5;
        secondRequest.InterviewDate = InterviewDate.AddDays(1);
        var secondCreated = await Interviews(fx, clock, push).CreateAsync(owner, applicationId, secondRequest);
        Assert.True(secondCreated.Success, string.Join("; ", secondCreated.Errors));
        var secondId = secondCreated.Data!.Id;
        fx.Db.Notifications.RemoveRange(fx.Db.Notifications);
        await fx.Db.SaveChangesAsync();
        push.UserIds.Clear();
        Detach(fx);
        var service = Interviews(fx, clock, push);

        var viaUpdate = await service.UpdateAsync(owner, firstId,
            new UpdateInterviewRequest { Status = InterviewStatus.Cancelled });
        Assert.True(viaUpdate.Success, string.Join("; ", viaUpdate.Errors));
        Assert.Equal(InterviewStatus.Cancelled, viaUpdate.Data!.Status);
        Assert.Equal(1L, await RevisionOf(fx, firstId));

        var viaCancel = await service.CancelAsync(owner, secondId);
        Assert.True(viaCancel.Success, string.Join("; ", viaCancel.Errors));
        Assert.Equal(InterviewStatus.Cancelled, viaCancel.Data!.Status);
        Assert.Equal(1L, await RevisionOf(fx, secondId));

        var notes = await fx.Db.Notifications.AsNoTracking().ToListAsync();
        Assert.Equal(2, notes.Count);
        Assert.All(notes, note =>
        {
            Assert.Equal(NotificationKinds.InterviewCancelled, note.Kind);
            Assert.Equal("Interview cancelled", note.Title);
            Assert.Contains("Status: Cancelled", note.Content!);
            Assert.DoesNotContain("InterviewUpdated", note.Kind!);
        });
        Assert.Equal(2, push.UserIds.Count);

        // Repeats are silent: no revision bump, no extra event, no extra push.
        var repeatUpdate = await service.UpdateAsync(owner, firstId,
            new UpdateInterviewRequest { Status = InterviewStatus.Cancelled });
        var repeatCancel = await service.CancelAsync(owner, secondId);
        Assert.True(repeatUpdate.Success);
        Assert.True(repeatCancel.Success);
        Assert.Equal(1L, await RevisionOf(fx, firstId));
        Assert.Equal(1L, await RevisionOf(fx, secondId));
        Assert.Equal(2, await fx.Db.Notifications.AsNoTracking().CountAsync());
        Assert.Equal(2, push.UserIds.Count);
        await fx.DisposeAsync();
    }

    [Fact]
    public async Task EditAfterCancellation_IsValidationErrorAndWritesNothing()
    {
        var (fx, owner, _, applicationId) = await SeedAsync();
        var clock = new FakeTimeProvider(Clock);
        var push = new RecordingBroadcaster();
        var service = Interviews(fx, clock, push);
        var interviewId = await ScheduleAsync(fx, owner, applicationId, clock, push);

        var cancelled = await service.CancelAsync(owner, interviewId);
        Assert.True(cancelled.Success, string.Join("; ", cancelled.Errors));
        Assert.Equal(1L, await RevisionOf(fx, interviewId));
        fx.Db.Notifications.RemoveRange(fx.Db.Notifications);
        await fx.Db.SaveChangesAsync();
        push.UserIds.Clear();
        Detach(fx);

        var edited = await service.UpdateAsync(owner, interviewId,
            new UpdateInterviewRequest { Notes = "  rescheduled notes  " });

        Assert.False(edited.Success);
        Assert.Equal(ServiceErrorType.Validation, edited.ErrorType);
        Assert.Equal(1L, await RevisionOf(fx, interviewId));
        var stored = await fx.Db.Interviews.AsNoTracking().SingleAsync();
        Assert.Equal("bring portfolio", stored.Notes);
        Assert.Equal(InterviewStatus.Cancelled, stored.Status);
        Assert.Empty(fx.Db.Notifications.AsNoTracking());
        Assert.Empty(push.UserIds);
        await fx.DisposeAsync();
    }

    [Fact]
    public async Task ConcurrentSameRevision_HasOneWinner()
    {
        await RaceAsync(
            (service, id, owner) => service.UpdateAsync(owner, id,
                new UpdateInterviewRequest { Round = 2 }),
            (service, id, owner) => service.UpdateAsync(owner, id,
                new UpdateInterviewRequest { Round = 2 }),
            NotificationKinds.InterviewUpdated);

        await RaceAsync(
            (service, id, owner) => service.CancelAsync(owner, id),
            (service, id, owner) => service.UpdateAsync(owner, id,
                new UpdateInterviewRequest { Round = 2 }),
            NotificationKinds.InterviewCancelled);

        await RaceAsync(
            (service, id, owner) => service.CancelAsync(owner, id),
            (service, id, owner) => service.CancelAsync(owner, id),
            NotificationKinds.InterviewCancelled);
    }

    private static async Task RaceAsync(
        Func<InterviewService, int, string, Task<ServiceResult<InterviewResponse>>> winner,
        Func<InterviewService, int, string, Task<ServiceResult<InterviewResponse>>> loser,
        string expectedKind)
    {
        var connectionString = NamedConnection();
        var (fx, owner, candidateUserId, applicationId) =
            await SeedAsync(connectionString: connectionString);
        var clock = new FakeTimeProvider(Clock);
        var push = new RecordingBroadcaster();
        var interviewId = await ScheduleAsync(fx, owner, applicationId, clock, push);
        fx.Db.Notifications.RemoveRange(fx.Db.Notifications);
        await fx.Db.SaveChangesAsync();
        push.UserIds.Clear();
        Detach(fx);

        var race = new CompetingServiceInterceptor(connectionString)
        {
            InterviewId = interviewId,
            Owner = owner,
            Clock = clock,
            Broadcaster = push,
            Winner = service => winner(service, interviewId, owner)
        };
        await using var losingFx = await TestFixture.CreateAsync(
            services => services.AddDbContext<ApplicationDbContext>(options => options.AddInterceptors(race)),
            connectionString);
        var losingService = Interviews(losingFx, clock, push);
        race.Arm();

        var lost = await loser(losingService, interviewId, owner);

        Assert.Equal(ServiceErrorType.Conflict, lost.ErrorType);
        Assert.Equal(1, race.ExternalWrites);
        Assert.True(race.WinnerResult!.Success, string.Join("; ", race.WinnerResult.Errors));
        Assert.Equal(1L, await RevisionOf(fx, interviewId));
        var note = Assert.Single(fx.Db.Notifications.AsNoTracking());
        Assert.Equal(expectedKind, note.Kind);
        Assert.Equal(candidateUserId, note.UserId);
        Assert.Equal(new[] { candidateUserId }, push.UserIds);
        await fx.DisposeAsync();
        await losingFx.DisposeAsync();
    }

    [Fact]
    public async Task MaximumInterviewFields_AreStoredFullyWithBoundedNotification()
    {
        var jobTitle = new string('J', 200);
        var location = new string('L', 2048);
        var notes = new string('n', 2000);
        var (fx, owner, _, applicationId) = await SeedAsync(jobTitle: jobTitle);
        var clock = new FakeTimeProvider(Clock);
        var push = new RecordingBroadcaster();
        var service = Interviews(fx, clock, push);

        var created = await service.CreateAsync(owner, applicationId, new CreateInterviewRequest
        {
            Round = 100,
            InterviewDate = InterviewDate,
            LocationOrLink = location,
            InterviewType = InterviewType.Onsite,
            Notes = notes
        });

        Assert.True(created.Success, string.Join("; ", created.Errors));
        var stored = Assert.Single(fx.Db.Interviews.AsNoTracking());
        Assert.Equal(100, stored.Round);
        Assert.Equal(location, stored.LocationOrLink);
        Assert.Equal(notes, stored.Notes);
        var scheduled = Assert.Single(fx.Db.Notifications.AsNoTracking(),
            note => note.Kind == NotificationKinds.InterviewScheduled);
        Assert.InRange(scheduled.Content!.Length, 1, 2000);
        Assert.Contains("Full interview details are available in Applications.", scheduled.Content!);

        Detach(fx);
        var updated = await service.UpdateAsync(owner, created.Data!.Id,
            new UpdateInterviewRequest { LocationOrLink = new string('R', 2048), Notes = new string('u', 2000) });
        Assert.True(updated.Success, string.Join("; ", updated.Errors));
        Assert.Equal(new string('R', 2048),
            (await fx.Db.Interviews.AsNoTracking().SingleAsync()).LocationOrLink);
        Assert.Equal(new string('u', 2000),
            (await fx.Db.Interviews.AsNoTracking().SingleAsync()).Notes);
        var updatedNote = Assert.Single(fx.Db.Notifications.AsNoTracking(),
            note => note.Kind == NotificationKinds.InterviewUpdated);
        Assert.InRange(updatedNote.Content!.Length, 1, 2000);
        Assert.Equal(1L, await RevisionOf(fx, created.Data!.Id));
        await fx.DisposeAsync();
    }

    [Fact]
    public async Task NotificationSaveFailure_RollsBackInterviewAndHistory()
    {
        var connectionString = NamedConnection();
        var (fx, owner, candidateUserId, applicationId) =
            await SeedAsync(connectionString: connectionString, status: ApplicationStatus.Shortlisted);
        var fail = new FailNotificationInsertInterceptor();
        await using var failingFx = await TestFixture.CreateAsync(
            services => services.AddDbContext<ApplicationDbContext>(options => options.AddInterceptors(fail)),
            connectionString);
        var clock = new FakeTimeProvider(Clock);
        var push = new RecordingBroadcaster();
        var service = Interviews(failingFx, clock, push);
        fail.Arm();

        await Assert.ThrowsAsync<DbUpdateException>(() =>
            service.CreateAsync(owner, applicationId, ScheduleRequest()));

        Assert.Empty(failingFx.Db.Interviews.AsNoTracking());
        Assert.Equal(ApplicationStatus.Shortlisted,
            await failingFx.Db.Applications.AsNoTracking().Where(a => a.Id == applicationId)
                .Select(a => a.CurrentStatus).SingleAsync());
        Assert.Empty(failingFx.Db.ApplicationStatusHistories.AsNoTracking());
        Assert.Empty(failingFx.Db.Notifications.AsNoTracking());
        Assert.Empty(push.UserIds);

        // Same context retry: failed call's own Added rows must not leak.
        var retry = await service.CreateAsync(owner, applicationId, ScheduleRequest());
        Assert.True(retry.Success, string.Join("; ", retry.Errors));
        Assert.Equal(1, await failingFx.Db.Interviews.AsNoTracking().CountAsync());
        Assert.Equal(ApplicationStatus.Interviewing,
            await failingFx.Db.Applications.AsNoTracking().Where(a => a.Id == applicationId)
                .Select(a => a.CurrentStatus).SingleAsync());
        Assert.Single(failingFx.Db.ApplicationStatusHistories.AsNoTracking());
        var note = Assert.Single(failingFx.Db.Notifications.AsNoTracking());
        Assert.Equal(candidateUserId, note.UserId);
        Assert.Equal(NotificationKinds.InterviewScheduled, note.Kind);
        Assert.Single(push.UserIds);
        await fx.DisposeAsync();
        await failingFx.DisposeAsync();
    }

    [Fact]
    public async Task LostRevisionCas_RetryOnSameContextSucceeds()
    {
        var connectionString = NamedConnection();
        var (fx, owner, candidateUserId, applicationId) = await SeedAsync(connectionString: connectionString);
        var clock = new FakeTimeProvider(Clock);
        var push = new RecordingBroadcaster();
        var interviewId = await ScheduleAsync(fx, owner, applicationId, clock, push);
        fx.Db.Notifications.RemoveRange(fx.Db.Notifications);
        await fx.Db.SaveChangesAsync();
        push.UserIds.Clear();
        Detach(fx);

        var race = new RevisionBumpInterceptor(connectionString) { InterviewId = interviewId, Round = 6 };
        await using var racingFx = await TestFixture.CreateAsync(
            services => services.AddDbContext<ApplicationDbContext>(options => options.AddInterceptors(race)),
            connectionString);
        var service = Interviews(racingFx, clock, push);
        race.Arm();

        var lost = await service.UpdateAsync(owner, interviewId,
            new UpdateInterviewRequest { Round = 2 });

        Assert.Equal(ServiceErrorType.Conflict, lost.ErrorType);
        Assert.Equal(1, race.ExternalWrites);
        Assert.Empty(racingFx.Db.Notifications.AsNoTracking());
        Assert.Empty(push.UserIds);

        // No Detach between calls: the same scoped context must read the winner.
        var retry = await service.UpdateAsync(owner, interviewId,
            new UpdateInterviewRequest { Round = 3 });

        Assert.True(retry.Success, string.Join("; ", retry.Errors));
        Assert.Equal(2L, await RevisionOf(racingFx, interviewId));
        Assert.Equal(3, (await racingFx.Db.Interviews.AsNoTracking().SingleAsync()).Round);
        var note = Assert.Single(racingFx.Db.Notifications.AsNoTracking());
        Assert.Equal(NotificationKinds.InterviewUpdated, note.Kind);
        Assert.Contains("Round 3", note.Content!);
        Assert.Equal(new[] { candidateUserId }, push.UserIds);
        await fx.DisposeAsync();
        await racingFx.DisposeAsync();
    }

    [Fact]
    public async Task UpdateAfterExternalWithdrawalStatusOnly_ConflictsWithoutChanges_ButCancelStillCleansUp()
    {
        var connectionString = NamedConnection();
        var (fx, owner, candidateUserId, applicationId) =
            await SeedAsync(connectionString: connectionString);
        var clock = new FakeTimeProvider(Clock);
        var push = new RecordingBroadcaster();
        var interviewId = await ScheduleAsync(fx, owner, applicationId, clock, push);
        fx.Db.Notifications.RemoveRange(fx.Db.Notifications);
        await fx.Db.SaveChangesAsync();
        push.UserIds.Clear();
        Detach(fx);

        // A withdrawal lands after this caller's read but before its guarded
        // write, changing only the application status (interview revision
        // deliberately untouched, as a raw external writer would leave it).
        var race = new WithdrawApplicationInterceptor(connectionString) { ApplicationId = applicationId };
        await using var racingFx = await TestFixture.CreateAsync(
            services => services.AddDbContext<ApplicationDbContext>(options => options.AddInterceptors(race)),
            connectionString);
        var service = Interviews(racingFx, clock, push);
        race.Arm();

        var rescheduled = await service.UpdateAsync(owner, interviewId,
            new UpdateInterviewRequest { Round = 9 });
        var completed = await service.UpdateAsync(owner, interviewId,
            new UpdateInterviewRequest { Status = InterviewStatus.Completed });

        Assert.Equal(ServiceErrorType.Conflict, rescheduled.ErrorType);
        Assert.Equal(ServiceErrorType.Conflict, completed.ErrorType);
        Assert.Equal(1, race.ExternalWrites);
        var stored = await racingFx.Db.Interviews.AsNoTracking().SingleAsync();
        Assert.Equal(InterviewStatus.Scheduled, stored.Status);
        Assert.Equal(0L, stored.Revision);
        Assert.Equal(4, stored.Round);
        Assert.Empty(racingFx.Db.Notifications.AsNoTracking());
        Assert.Empty(push.UserIds);

        // Plain cancellation is cleanup, not a reschedule: still available.
        var cancelled = await service.CancelAsync(owner, interviewId);

        Assert.True(cancelled.Success, string.Join("; ", cancelled.Errors));
        Assert.Equal(InterviewStatus.Cancelled, cancelled.Data!.Status);
        Assert.Equal(1L, await RevisionOf(racingFx, interviewId));
        var note = Assert.Single(racingFx.Db.Notifications.AsNoTracking());
        Assert.Equal(NotificationKinds.InterviewCancelled, note.Kind);
        Assert.Equal(candidateUserId, note.UserId);
        Assert.Single(push.UserIds);
        await fx.DisposeAsync();
        await racingFx.DisposeAsync();
    }

    [Fact]
    public async Task FailedInterviewSave_DetachesOnlyItsOwnAddedEntities()
    {
        var connectionString = NamedConnection();
        var (fx, owner, candidateUserId, applicationId) = await SeedAsync(connectionString: connectionString);
        var fail = new FailNotificationInsertInterceptor();
        await using var failingFx = await TestFixture.CreateAsync(
            services => services.AddDbContext<ApplicationDbContext>(options => options.AddInterceptors(fail)),
            connectionString);
        var unrelated = new Notification
        {
            UserId = candidateUserId,
            Title = "Unrelated",
            CreatedAt = Clock.UtcDateTime
        };
        failingFx.Db.Notifications.Add(unrelated);
        await failingFx.Db.SaveChangesAsync();
        // Track a second, unrelated Added row on the same context.
        var unrelatedAdded = new Notification
        {
            UserId = owner,
            Title = "Unrelated added",
            CreatedAt = Clock.UtcDateTime
        };
        failingFx.Db.Notifications.Add(unrelatedAdded);
        var clock = new FakeTimeProvider(Clock);
        var push = new RecordingBroadcaster();
        var service = Interviews(failingFx, clock, push);
        fail.Arm();

        await Assert.ThrowsAsync<DbUpdateException>(() =>
            service.CreateAsync(owner, applicationId, ScheduleRequest()));

        Assert.Equal(EntityState.Added, failingFx.Db.Entry(unrelatedAdded).State);
        Assert.DoesNotContain(failingFx.Db.ChangeTracker.Entries<Interview>(),
            entry => entry.State == EntityState.Added);
        Assert.DoesNotContain(failingFx.Db.ChangeTracker.Entries<ApplicationStatusHistory>(),
            entry => entry.State == EntityState.Added);
        Assert.DoesNotContain(failingFx.Db.ChangeTracker.Entries<Notification>(),
            entry => entry.State == EntityState.Added && entry.Entity != unrelatedAdded);

        var retry = await service.CreateAsync(owner, applicationId, ScheduleRequest());
        Assert.True(retry.Success, string.Join("; ", retry.Errors));
        Assert.Equal(3, await failingFx.Db.Notifications.AsNoTracking().CountAsync());
        Assert.Single(push.UserIds);
        await fx.DisposeAsync();
        await failingFx.DisposeAsync();
    }

    [Fact]
    public async Task CancelledSave_LeavesNoRowsNoPushAndNoStaleAddedEntities()
    {
        var connectionString = NamedConnection();
        var (fx, owner, _, applicationId) =
            await SeedAsync(connectionString: connectionString, status: ApplicationStatus.Shortlisted);
        using var cancel = new CancellationTokenSource();
        var fail = new FailNotificationInsertInterceptor(cancel);
        await using var failingFx = await TestFixture.CreateAsync(
            services => services.AddDbContext<ApplicationDbContext>(options => options.AddInterceptors(fail)),
            connectionString);
        var push = new RecordingBroadcaster();
        var service = Interviews(failingFx, new FakeTimeProvider(Clock), push);
        fail.Arm();

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            service.CreateAsync(owner, applicationId, ScheduleRequest(), cancel.Token));

        Assert.Empty(failingFx.Db.Interviews.AsNoTracking());
        Assert.Equal(ApplicationStatus.Shortlisted,
            await failingFx.Db.Applications.AsNoTracking().Where(a => a.Id == applicationId)
                .Select(a => a.CurrentStatus).SingleAsync());
        Assert.Empty(failingFx.Db.ApplicationStatusHistories.AsNoTracking());
        Assert.Empty(failingFx.Db.Notifications.AsNoTracking());
        Assert.Empty(push.UserIds);
        Assert.DoesNotContain(failingFx.Db.ChangeTracker.Entries<Interview>(),
            entry => entry.State == EntityState.Added);
        Assert.DoesNotContain(failingFx.Db.ChangeTracker.Entries<ApplicationStatusHistory>(),
            entry => entry.State == EntityState.Added);
        await fx.DisposeAsync();
        await failingFx.DisposeAsync();
    }

    [Fact]
    public async Task InactiveCandidate_CreateAndUpdateBlockedButCancelStillWorks()
    {
        var (fx, owner, _, applicationId) = await SeedAsync(active: false);
        var clock = new FakeTimeProvider(Clock);
        var push = new RecordingBroadcaster();
        var service = Interviews(fx, clock, push);
        var seeded = new Interview
        {
            ApplicationId = applicationId,
            Round = 1,
            InterviewDate = InterviewDate,
            InterviewType = InterviewType.Online,
            Status = InterviewStatus.Scheduled,
            Revision = 0
        };
        fx.Db.Interviews.Add(seeded);
        await fx.Db.SaveChangesAsync();
        Detach(fx);

        var created = await service.CreateAsync(owner, applicationId, ScheduleRequest());
        Assert.False(created.Success);
        Assert.Equal(ServiceErrorType.Conflict, created.ErrorType);
        Assert.Equal("Candidate account is unavailable.", Assert.Single(created.Errors));

        var updated = await service.UpdateAsync(owner, seeded.Id,
            new UpdateInterviewRequest { Round = 5 });
        Assert.False(updated.Success);
        Assert.Equal(ServiceErrorType.Conflict, updated.ErrorType);
        Assert.Equal("Candidate account is unavailable.", Assert.Single(updated.Errors));

        // Cancellation is cleanup and stays available for a locked candidate.
        var cancelled = await service.CancelAsync(owner, seeded.Id);
        Assert.True(cancelled.Success, string.Join("; ", cancelled.Errors));
        Assert.Equal(1L, await RevisionOf(fx, seeded.Id));
        Assert.Empty(fx.Db.Notifications.AsNoTracking());
        Assert.Empty(push.UserIds);
        await fx.DisposeAsync();
    }

    [Fact]
    public async Task LockedCandidate_BundledCancelEditsBlockedButPureCancelAllowed()
    {
        var (fx, owner, _, applicationId) = await SeedAsync(active: false);
        var clock = new FakeTimeProvider(Clock);
        var push = new RecordingBroadcaster();
        var service = Interviews(fx, clock, push);
        var seeded = new Interview
        {
            ApplicationId = applicationId,
            Round = 1,
            InterviewDate = InterviewDate,
            InterviewType = InterviewType.Online,
            Status = InterviewStatus.Scheduled,
            Revision = 0
        };
        fx.Db.Interviews.Add(seeded);
        await fx.Db.SaveChangesAsync();
        Detach(fx);

        // A cancel bundled with field edits is not cleanup-only: it loses.
        var bundled = await service.UpdateAsync(owner, seeded.Id,
            new UpdateInterviewRequest { Status = InterviewStatus.Cancelled, Round = 9 });
        Assert.False(bundled.Success);
        Assert.Equal(ServiceErrorType.Conflict, bundled.ErrorType);
        Assert.Equal("Candidate account is unavailable.", Assert.Single(bundled.Errors));
        var stored = await fx.Db.Interviews.AsNoTracking().SingleAsync(row => row.Id == seeded.Id);
        Assert.Equal(InterviewStatus.Scheduled, stored.Status);
        Assert.Equal(1, stored.Round);
        Assert.Equal(0L, stored.Revision);
        Detach(fx);

        // A status-only cancel remains available and writes no notification.
        var pure = await service.UpdateAsync(owner, seeded.Id,
            new UpdateInterviewRequest { Status = InterviewStatus.Cancelled });
        Assert.True(pure.Success, string.Join("; ", pure.Errors));
        Assert.Equal(InterviewStatus.Cancelled, pure.Data!.Status);
        Assert.Equal(1L, await RevisionOf(fx, seeded.Id));
        Assert.Empty(fx.Db.Notifications.AsNoTracking());
        Assert.Empty(push.UserIds);
        await fx.DisposeAsync();
    }

    [Fact]
    public async Task LockedCandidate_IdenticalRepeatUpdateIsSilentNoOp()
    {
        var (fx, owner, _, applicationId) = await SeedAsync(active: false);
        var clock = new FakeTimeProvider(Clock);
        var push = new RecordingBroadcaster();
        var service = Interviews(fx, clock, push);
        var seeded = new Interview
        {
            ApplicationId = applicationId,
            Round = 3,
            InterviewDate = InterviewDate,
            InterviewType = InterviewType.Online,
            Notes = "keep",
            Status = InterviewStatus.Scheduled,
            Revision = 2
        };
        fx.Db.Interviews.Add(seeded);
        await fx.Db.SaveChangesAsync();
        Detach(fx);

        var repeat = await service.UpdateAsync(owner, seeded.Id,
            new UpdateInterviewRequest { Round = 3, Notes = "keep" });

        Assert.True(repeat.Success, string.Join("; ", repeat.Errors));
        Assert.Equal(3, repeat.Data!.Round);
        Assert.Equal(2L, await RevisionOf(fx, seeded.Id));
        Assert.Empty(fx.Db.Notifications.AsNoTracking());
        Assert.Empty(push.UserIds);
        await fx.DisposeAsync();
    }

    [Fact]
    public async Task Create_DeactivationAfterCheck_LosesUnderLock()
    {
        var connectionString = NamedConnection();
        var (fx, owner, candidateUserId, applicationId) = await SeedAsync(connectionString);
        var clock = new FakeTimeProvider(Clock);
        fx.Db.ChangeTracker.Clear();

        var race = new DeactivateCandidateAtTransactionStartInterceptor(connectionString)
        {
            UserId = candidateUserId
        };
        await using var racingFx = await TestFixture.CreateAsync(
            services => services.AddDbContext<ApplicationDbContext>(options => options.AddInterceptors(race)),
            connectionString);
        var push = new RecordingBroadcaster();
        race.Arm();

        var created = await Interviews(racingFx, clock, push).CreateAsync(owner, applicationId, ScheduleRequest());

        Assert.False(created.Success);
        Assert.Equal(ServiceErrorType.Conflict, created.ErrorType);
        Assert.Equal("Candidate account is unavailable.", Assert.Single(created.Errors));
        Assert.Equal(1, race.ExternalWrites);
        Assert.Empty(racingFx.Db.Interviews.AsNoTracking());
        Assert.Equal(ApplicationStatus.Pending,
            await racingFx.Db.Applications.AsNoTracking().Where(a => a.Id == applicationId)
                .Select(a => a.CurrentStatus).SingleAsync());
        Assert.Empty(racingFx.Db.ApplicationStatusHistories.AsNoTracking());
        Assert.Empty(racingFx.Db.Notifications.AsNoTracking());
        Assert.Empty(push.UserIds);
        await fx.DisposeAsync();
    }

    [Fact]
    public async Task UpdateComplete_DeactivationAfterCheck_LosesUnderLock()
    {
        var connectionString = NamedConnection();
        var (fx, owner, candidateUserId, applicationId) = await SeedAsync(connectionString);
        var clock = new FakeTimeProvider(Clock);
        var mainPush = new RecordingBroadcaster();
        var interviewId = await ScheduleAsync(fx, owner, applicationId, clock, mainPush);
        Detach(fx);

        var race = new DeactivateCandidateAtTransactionStartInterceptor(connectionString)
        {
            UserId = candidateUserId
        };
        await using var racingFx = await TestFixture.CreateAsync(
            services => services.AddDbContext<ApplicationDbContext>(options => options.AddInterceptors(race)),
            connectionString);
        var push = new RecordingBroadcaster();
        race.Arm();

        var completed = await Interviews(racingFx, clock, push).UpdateAsync(owner, interviewId,
            new UpdateInterviewRequest { Status = InterviewStatus.Completed });

        Assert.False(completed.Success);
        Assert.Equal(ServiceErrorType.Conflict, completed.ErrorType);
        Assert.Equal("Candidate account is unavailable.", Assert.Single(completed.Errors));
        Assert.Equal(1, race.ExternalWrites);
        var stored = await racingFx.Db.Interviews.AsNoTracking().SingleAsync(row => row.Id == interviewId);
        Assert.Equal(InterviewStatus.Scheduled, stored.Status);
        Assert.Equal(0L, stored.Revision);
        Assert.Single(racingFx.Db.Notifications.AsNoTracking());
        Assert.Empty(push.UserIds);
        await fx.DisposeAsync();
    }

    [Theory]
    [InlineData(InterviewStatus.Completed)]
    [InlineData(InterviewStatus.Cancelled)]
    public async Task Update_TerminalInterview_FieldEditsAreValidationErrors(InterviewStatus terminal)
    {
        var (fx, owner, _, applicationId) = await SeedAsync(status: ApplicationStatus.Interviewing);
        var clock = new FakeTimeProvider(Clock);
        var seeded = new Interview
        {
            ApplicationId = applicationId,
            Round = 2,
            InterviewDate = InterviewDate,
            LocationOrLink = "Room A",
            InterviewType = InterviewType.Onsite,
            Notes = "original",
            InternalNotes = "internal original",
            Status = terminal,
            Revision = 7
        };
        fx.Db.Interviews.Add(seeded);
        await fx.Db.SaveChangesAsync();
        Detach(fx);

        var editedLocation = await Interviews(fx, clock).UpdateAsync(owner, seeded.Id,
            new UpdateInterviewRequest { LocationOrLink = "Room B" });
        Assert.False(editedLocation.Success);
        Assert.Equal(ServiceErrorType.Validation, editedLocation.ErrorType);

        var editedRound = await Interviews(fx, clock).UpdateAsync(owner, seeded.Id,
            new UpdateInterviewRequest { Round = 9 });
        Assert.False(editedRound.Success);
        Assert.Equal(ServiceErrorType.Validation, editedRound.ErrorType);

        var editedNotes = await Interviews(fx, clock).UpdateAsync(owner, seeded.Id,
            new UpdateInterviewRequest { Notes = "changed" });
        Assert.False(editedNotes.Success);
        Assert.Equal(ServiceErrorType.Validation, editedNotes.ErrorType);

        var editedDate = await Interviews(fx, clock).UpdateAsync(owner, seeded.Id,
            new UpdateInterviewRequest { InterviewDate = InterviewDate.AddDays(3) });
        Assert.False(editedDate.Success);
        Assert.Equal(ServiceErrorType.Validation, editedDate.ErrorType);

        var editedType = await Interviews(fx, clock).UpdateAsync(owner, seeded.Id,
            new UpdateInterviewRequest { InterviewType = InterviewType.Phone });
        Assert.False(editedType.Success);
        Assert.Equal(ServiceErrorType.Validation, editedType.ErrorType);

        var editedInternalNotes = await Interviews(fx, clock).UpdateAsync(owner, seeded.Id,
            new UpdateInterviewRequest { InternalNotes = "changed internal" });
        Assert.False(editedInternalNotes.Success);
        Assert.Equal(ServiceErrorType.Validation, editedInternalNotes.ErrorType);

        var stored = await fx.Db.Interviews.AsNoTracking().SingleAsync(row => row.Id == seeded.Id);
        Assert.Equal(2, stored.Round);
        Assert.Equal("Room A", stored.LocationOrLink);
        Assert.Equal(InterviewType.Onsite, stored.InterviewType);
        Assert.Equal("original", stored.Notes);
        Assert.Equal("internal original", stored.InternalNotes);
        Assert.Equal(InterviewDate, stored.InterviewDate);
        Assert.Equal(terminal, stored.Status);
        Assert.Equal(7L, stored.Revision);
        Assert.Empty(fx.Db.Notifications.AsNoTracking());
        await fx.DisposeAsync();
    }

    /// <summary>
    /// Fires once after selection but before the guarded write: a real second
    /// context performs the winning service call over the same named database.
    /// </summary>
    /// <summary>Deactivates the candidate once, at transaction start (after the caller's pre-tx check).</summary>
    private sealed class DeactivateCandidateAtTransactionStartInterceptor(string connectionString) : DbTransactionInterceptor
    {
        private int armed;

        public string UserId { get; init; } = string.Empty;
        public int ExternalWrites { get; private set; }

        public void Arm() => Interlocked.Exchange(ref armed, 1);

        public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
            DbConnection connection,
            TransactionStartingEventData eventData,
            InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref armed, 0) == 1)
            {
                await using var db = new ApplicationDbContext(
                    new DbContextOptionsBuilder<ApplicationDbContext>()
                        .UseSqlite(connectionString)
                        .Options);
                ExternalWrites += await db.Users
                    .Where(user => user.Id == UserId)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(user => user.IsActive, false),
                        cancellationToken);
            }

            return result;
        }
    }

    private sealed class CompetingServiceInterceptor(string connectionString) : DbTransactionInterceptor
    {
        private int armed;

        public int InterviewId { get; init; }
        public string Owner { get; init; } = default!;
        public TimeProvider Clock { get; init; } = TimeProvider.System;
        public INotificationBroadcaster? Broadcaster { get; init; }
        public Func<InterviewService, Task<ServiceResult<InterviewResponse>>> Winner { get; init; } = default!;
        public int ExternalWrites { get; private set; }
        public ServiceResult<InterviewResponse>? WinnerResult { get; private set; }

        public void Arm() => Interlocked.Exchange(ref armed, 1);

        public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
            DbConnection connection,
            TransactionStartingEventData eventData,
            InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref armed, 0) == 1)
            {
                await using var db = new ApplicationDbContext(
                    new DbContextOptionsBuilder<ApplicationDbContext>()
                        .UseSqlite(connectionString)
                        .Options);
                var service = new InterviewService(
                    new ApplicantRepository(db), Clock, NullLogger<InterviewService>.Instance, Broadcaster);
                WinnerResult = await Winner(service);
                ExternalWrites++;
            }

            return result;
        }
    }

    /// <summary>Advances the winner's row without emitting a notification.</summary>
    private sealed class RevisionBumpInterceptor(string connectionString) : DbTransactionInterceptor
    {
        private int armed;

        public int InterviewId { get; init; }
        public int Round { get; init; }
        public int ExternalWrites { get; private set; }

        public void Arm() => Interlocked.Exchange(ref armed, 1);

        public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
            DbConnection connection,
            TransactionStartingEventData eventData,
            InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref armed, 0) == 1)
            {
                await using var db = new ApplicationDbContext(
                    new DbContextOptionsBuilder<ApplicationDbContext>()
                        .UseSqlite(connectionString)
                        .Options);
                ExternalWrites += await db.Interviews
                    .Where(interview => interview.Id == InterviewId)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(interview => interview.Round, Round)
                        .SetProperty(interview => interview.Revision, interview => interview.Revision + 1),
                        cancellationToken);
            }

            return result;
        }
    }

    /// <summary>Withdraws the application (status only) once, at transaction start.</summary>
    private sealed class WithdrawApplicationInterceptor(string connectionString) : DbTransactionInterceptor
    {
        private int armed;

        public int ApplicationId { get; init; }
        public int ExternalWrites { get; private set; }

        public void Arm() => Interlocked.Exchange(ref armed, 1);

        public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
            DbConnection connection,
            TransactionStartingEventData eventData,
            InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref armed, 0) == 1)
            {
                await using var db = new ApplicationDbContext(
                    new DbContextOptionsBuilder<ApplicationDbContext>()
                        .UseSqlite(connectionString)
                        .Options);
                ExternalWrites += await db.Applications
                    .Where(application => application.Id == ApplicationId)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(application => application.CurrentStatus, ApplicationStatus.Withdrawn),
                        cancellationToken);
            }

            return result;
        }
    }

    /// <summary>Fails or cancels on the first notification insert of one call.</summary>
    private sealed class FailNotificationInsertInterceptor(CancellationTokenSource? cancel = null)
        : SaveChangesInterceptor
    {
        private int armed;

        public void Arm() => Volatile.Write(ref armed, 1);

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref armed) == 1
                && eventData.Context!.ChangeTracker.Entries<Notification>()
                    .Any(entry => entry.State == EntityState.Added))
            {
                Interlocked.Exchange(ref armed, 0);
                if (cancel is not null)
                {
                    cancel.Cancel();
                    throw new OperationCanceledException(cancel.Token);
                }
                throw new DbUpdateException("Notification insert failed.");
            }

            return ValueTask.FromResult(result);
        }
    }
}
