using hotjob.Data;
using hotjob.DTOs.Employer;
using hotjob.Models;
using hotjob.Models.Application;
using hotjob.Models.Job;
using hotjob.Models.Resume;
using hotjob.Models.Users;
using hotjob.Repositories.Employer;
using hotjob.Services.Candidate;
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
/// Producer contract for application-submitted and manual employer messages:
/// server-resolved recipients, typed bounded content, clock, and post-commit signaling.
/// </summary>
public sealed class RecruitmentNotificationTests
{
    private static readonly DateTimeOffset Clock = new(2026, 11, 28, 9, 0, 0, TimeSpan.Zero);

    private static NotificationService Notifier(TestFixture fx, INotificationBroadcaster? push = null) =>
        Notifier(fx, TimeProvider.System, push);

    private static NotificationService Notifier(
        TestFixture fx, TimeProvider clock, INotificationBroadcaster? push = null) =>
        new(new ApplicantRepository(fx.Db), clock, push ?? new RecordingBroadcaster());

    private static async Task<CompanyProfile> SeedCompanyAsync(TestFixture fx, string name = "Co")
    {
        var company = new CompanyProfile { CompanyName = name, Status = CompanyStatus.Approved };
        fx.Db.CompanyProfiles.Add(company);
        await fx.Db.SaveChangesAsync();
        return company;
    }

    private static async Task<string> SeedEmployerAsync(
        TestFixture fx,
        string email,
        int companyId,
        MembershipStatus membership = MembershipStatus.Active,
        bool employerActive = true,
        bool userActive = true,
        bool isOwner = false)
    {
        var user = await fx.SeedUserAsync(email, "Str0ng!Pass", AppRoles.Employer);
        if (!userActive)
        {
            user.IsActive = false;
            await fx.UserManager.UpdateAsync(user);
        }
        fx.Db.Employers.Add(new Employer
        {
            UserId = user.Id,
            CompanyProfileId = companyId,
            FullName = email,
            IsOwner = isOwner,
            MembershipStatus = membership,
            IsActive = employerActive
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

    private static async Task<(string UserId, int CandidateId, int ResumeId)> SeedCandidateAsync(
        TestFixture fx,
        string fullName = "Lan Nguyen",
        string fileUrl = "/uploads/cv/secret.pdf",
        string summary = "SECRET_SNAPSHOT")
    {
        var user = await fx.SeedUserAsync($"candidate-{Guid.NewGuid():N}@example.com", "Str0ng!Pass", AppRoles.Candidate);
        var candidate = new Candidate { UserId = user.Id, FullName = fullName };
        fx.Db.Candidates.Add(candidate);
        await fx.Db.SaveChangesAsync();
        var resume = new Resume
        {
            CandidateId = candidate.Id,
            Title = "Backend CV",
            Summary = summary,
            FileUrl = fileUrl,
            IsPrimary = true
        };
        fx.Db.Resumes.Add(resume);
        await fx.Db.SaveChangesAsync();
        return (user.Id, candidate.Id, resume.Id);
    }

    private static async Task<int> SeedApplicationAsync(TestFixture fx, int jobId, int resumeId, int candidateId)
    {
        var application = new Application
        {
            JobPostingId = jobId,
            ResumeId = resumeId,
            CandidateId = candidateId,
            CurrentStatus = ApplicationStatus.Pending,
            AppliedAt = Clock.UtcDateTime
        };
        fx.Db.Applications.Add(application);
        await fx.Db.SaveChangesAsync();
        return application.Id;
    }

    private static void Detach(TestFixture fx)
    {
        foreach (var entry in fx.Db.ChangeTracker.Entries().ToArray())
            entry.State = EntityState.Detached;
    }

    [Fact]
    public async Task Apply_NotifiesDistinctEligibleCompanyEmployers()
    {
        await using var fx = await TestFixture.CreateAsync();
        var company = await SeedCompanyAsync(fx);
        var owner = await SeedEmployerAsync(fx, "owner@example.com", company.Id, isOwner: true);
        var member = await SeedEmployerAsync(fx, "member@example.com", company.Id);
        // A second employer row for the owner must not produce a second message.
        fx.Db.Employers.Add(new Employer
        {
            UserId = owner,
            CompanyProfileId = company.Id,
            FullName = "Owner duplicate",
            MembershipStatus = MembershipStatus.Active
        });
        await fx.Db.SaveChangesAsync();
        await SeedEmployerAsync(fx, "inactive-employer@example.com", company.Id, employerActive: false);
        await SeedEmployerAsync(fx, "pending@example.com", company.Id, MembershipStatus.Pending);
        await SeedEmployerAsync(fx, "rejected@example.com", company.Id, MembershipStatus.Rejected);
        await SeedEmployerAsync(fx, "disabled@example.com", company.Id, userActive: false);
        var other = await SeedCompanyAsync(fx, "Other");
        await SeedEmployerAsync(fx, "other-hr@example.com", other.Id);
        var job = await SeedJobAsync(fx, company.Id);
        var (candidateUserId, _, resumeId) = await SeedCandidateAsync(fx);
        var push = new RecordingBroadcaster();
        var service = new ApplicationService(fx.Db, new FakeTimeProvider(Clock),
            NullLogger<ApplicationService>.Instance, push);

        var result = await service.ApplyAsync(candidateUserId, job.Id, resumeId, null);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        var notes = await fx.Db.Notifications.AsNoTracking().ToListAsync();
        Assert.Equal(2, notes.Count);
        Assert.Equal(
            new[] { owner, member }.OrderBy(id => id, StringComparer.Ordinal),
            notes.Select(note => note.UserId).OrderBy(id => id, StringComparer.Ordinal));
        Assert.All(notes, note =>
        {
            Assert.Equal(NotificationKinds.ApplicationSubmitted, note.Kind);
            Assert.Null(note.RelatedJobPostingId);
            Assert.Equal(Clock.UtcDateTime, note.CreatedAt);
            Assert.False(note.IsRead);
            Assert.Equal("New application for Backend Engineer", note.Title);
            Assert.Equal("Lan Nguyen applied for \"Backend Engineer\" with the resume \"Backend CV\".", note.Content);
            Assert.True(note.Title.Length <= 200);
            Assert.True(note.Content!.Length <= 2000);
            Assert.DoesNotContain("SECRET_SNAPSHOT", note.Content);
            Assert.DoesNotContain("/uploads/cv/secret.pdf", note.Content);
        });
        Assert.Equal(2, push.UserIds.Count);
        Assert.All(push.UserIds, id => Assert.Contains(id, new[] { owner, member }));
    }

    [Fact]
    public async Task Apply_MaximumJobTitle_UsesEllipsisInTitleAndFullTitleInContent()
    {
        await using var fx = await TestFixture.CreateAsync();
        var company = await SeedCompanyAsync(fx);
        await SeedEmployerAsync(fx, "owner@example.com", company.Id);
        var jobTitle = new string('J', 200);
        var job = await SeedJobAsync(fx, company.Id, jobTitle);
        var (candidateUserId, _, resumeId) = await SeedCandidateAsync(fx);

        var result = await new ApplicationService(fx.Db, new FakeTimeProvider(Clock),
            NullLogger<ApplicationService>.Instance).ApplyAsync(candidateUserId, job.Id, resumeId, null);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        var note = await fx.Db.Notifications.AsNoTracking().SingleAsync();
        Assert.InRange(note.Title.Length, 1, 200);
        Assert.EndsWith("…", note.Title);
        Assert.Contains(jobTitle, note.Content);
        Assert.InRange(note.Content!.Length, 1, 2000);
    }

    [Fact]
    public async Task DuplicateApply_DoesNotCreateMoreNotifications()
    {
        await using var fx = await TestFixture.CreateAsync();
        var company = await SeedCompanyAsync(fx);
        await SeedEmployerAsync(fx, "owner@example.com", company.Id);
        var job = await SeedJobAsync(fx, company.Id);
        var (candidateUserId, _, resumeId) = await SeedCandidateAsync(fx);
        var service = new ApplicationService(fx.Db, new FakeTimeProvider(Clock),
            NullLogger<ApplicationService>.Instance, new RecordingBroadcaster());

        Assert.True((await service.ApplyAsync(candidateUserId, job.Id, resumeId, null)).Success);
        var applications = await fx.Db.Applications.CountAsync();
        var history = await fx.Db.ApplicationStatusHistories.CountAsync();
        var notifications = await fx.Db.Notifications.CountAsync();

        var second = await service.ApplyAsync(candidateUserId, job.Id, resumeId, "again");

        Assert.False(second.Success);
        Assert.Equal(ServiceErrorType.Conflict, second.ErrorType);
        Assert.Equal(applications, await fx.Db.Applications.CountAsync());
        Assert.Equal(history, await fx.Db.ApplicationStatusHistories.CountAsync());
        Assert.Equal(notifications, await fx.Db.Notifications.CountAsync());
    }

    [Fact]
    public async Task ManualMessage_ValidatesTrimmedLimitsAndOwnership()
    {
        await using var fx = await TestFixture.CreateAsync();
        var company = await SeedCompanyAsync(fx);
        var owner = await SeedEmployerAsync(fx, "hr@example.com", company.Id);
        var job = await SeedJobAsync(fx, company.Id);
        var (candidateUserId, candidateId, resumeId) = await SeedCandidateAsync(fx);
        var appId = await SeedApplicationAsync(fx, job.Id, resumeId, candidateId);
        var other = await SeedCompanyAsync(fx, "Other");
        var (_, otherCandidateId, otherResumeId) = await SeedCandidateAsync(fx, "Other Person");
        var otherJob = await SeedJobAsync(fx, other.Id, "Other Job");
        var foreignAppId = await SeedApplicationAsync(fx, otherJob.Id, otherResumeId, otherCandidateId);
        Detach(fx);
        var push = new RecordingBroadcaster();
        var service = Notifier(fx, push);

        var valid = await service.NotifyAsync(owner, appId, new SendNotificationRequest
        {
            Title = new string('a', 200),
            Content = new string('b', 2000)
        });

        Assert.True(valid.Success, string.Join("; ", valid.Errors));
        var first = await fx.Db.Notifications.AsNoTracking().SingleAsync();
        Assert.Equal(200, first.Title.Length);
        Assert.Equal(2000, first.Content!.Length);
        Assert.Equal(NotificationKinds.EmployerMessage, first.Kind);
        Assert.Null(first.RelatedJobPostingId);
        Assert.Single(push.UserIds);

        foreach (var request in new[]
        {
            new SendNotificationRequest { Title = new string('a', 201) },
            new SendNotificationRequest { Title = "   " },
            new SendNotificationRequest { Title = "Hi", Content = new string('c', 2001) }
        })
        {
            var invalid = await service.NotifyAsync(owner, appId, request);
            Assert.False(invalid.Success);
            Assert.Equal(ServiceErrorType.Validation, invalid.ErrorType);
        }
        Assert.Equal(1, await fx.Db.Notifications.CountAsync());
        Assert.Single(push.UserIds);

        var blankContent = await service.NotifyAsync(owner, appId, new SendNotificationRequest
        {
            Title = "   Hello   ",
            Content = "   "
        });

        Assert.True(blankContent.Success, string.Join("; ", blankContent.Errors));
        var optional = await fx.Db.Notifications.AsNoTracking()
            .SingleAsync(note => note.Id != first.Id);
        Assert.Equal("Hello", optional.Title);
        Assert.Null(optional.Content);
        Assert.Equal(2, await fx.Db.Notifications.CountAsync());

        var foreign = await service.NotifyAsync(owner, foreignAppId, new SendNotificationRequest { Title = "Hi" });
        Assert.False(foreign.Success);
        Assert.Equal(ServiceErrorType.NotFound, foreign.ErrorType);

        var user = await fx.UserManager.FindByIdAsync(candidateUserId);
        Assert.NotNull(user);
        user!.IsActive = false;
        await fx.UserManager.UpdateAsync(user);
        Detach(fx);

        var unavailable = await service.NotifyAsync(owner, appId, new SendNotificationRequest { Title = "Hi" });

        Assert.False(unavailable.Success);
        Assert.Equal(ServiceErrorType.Conflict, unavailable.ErrorType);
        Assert.Equal("Candidate account is unavailable.", Assert.Single(unavailable.Errors));
        Assert.Equal(2, await fx.Db.Notifications.CountAsync());
        Assert.Equal(2, push.UserIds.Count);
    }

    [Fact]
    public async Task ManualMessage_UsesClockAndDoesNotExposeCv()
    {
        await using var fx = await TestFixture.CreateAsync();
        var company = await SeedCompanyAsync(fx);
        var owner = await SeedEmployerAsync(fx, "hr@example.com", company.Id);
        var job = await SeedJobAsync(fx, company.Id);
        var (candidateUserId, candidateId, resumeId) = await SeedCandidateAsync(fx);
        var clock = new FakeTimeProvider(Clock);
        var apply = new ApplicationService(fx.Db, clock, NullLogger<ApplicationService>.Instance);
        Assert.True((await apply.ApplyAsync(candidateUserId, job.Id, resumeId, null)).Success);

        Detach(fx);
        var push = new RecordingBroadcaster();
        var service = Notifier(fx, clock, push);
        var sent = await service.NotifyAsync(owner, await fx.Db.Applications.Select(row => row.Id).SingleAsync(),
            new SendNotificationRequest { Title = "Next steps", Content = "Please prepare." });

        Assert.True(sent.Success, string.Join("; ", sent.Errors));
        var notes = await fx.Db.Notifications.AsNoTracking().ToListAsync();
        var generated = Assert.Single(notes, note => note.Kind == NotificationKinds.ApplicationSubmitted);
        var manual = Assert.Single(notes, note => note.Kind == NotificationKinds.EmployerMessage);
        Assert.Equal(Clock.UtcDateTime, generated.CreatedAt);
        Assert.Equal(Clock.UtcDateTime, manual.CreatedAt);
        Assert.DoesNotContain("SECRET_SNAPSHOT", generated.Content);
        Assert.DoesNotContain("/uploads/cv/secret.pdf", generated.Content);
        Assert.DoesNotContain("SECRET_SNAPSHOT", manual.Content);
        Assert.DoesNotContain("/uploads/cv/secret.pdf", manual.Content);
    }

    [Fact]
    public async Task CommittedApplyAndManualMessage_CancelledRealtimeStillSucceed()
    {
        await using var fx = await TestFixture.CreateAsync();
        var company = await SeedCompanyAsync(fx);
        var owner = await SeedEmployerAsync(fx, "hr@example.com", company.Id);
        var job = await SeedJobAsync(fx, company.Id);
        var (candidateUserId, candidateId, resumeId) = await SeedCandidateAsync(fx);
        var clock = new FakeTimeProvider(Clock);
        var broadcaster = new NotificationBroadcaster(new CancelingRealtime(),
            NullLogger<NotificationBroadcaster>.Instance);

        var apply = new ApplicationService(fx.Db, clock, NullLogger<ApplicationService>.Instance, broadcaster);
        var applied = await apply.ApplyAsync(candidateUserId, job.Id, resumeId, null);

        Assert.True(applied.Success, string.Join("; ", applied.Errors));
        var committedAfterApply = await fx.Db.Notifications.AsNoTracking().CountAsync();

        Detach(fx);
        var service = new NotificationService(new ApplicantRepository(fx.Db), clock, broadcaster);
        var sent = await service.NotifyAsync(owner, await fx.Db.Applications.Select(row => row.Id).SingleAsync(),
            new SendNotificationRequest { Title = "Still committed", Content = "Delivery unknown." });

        Assert.True(sent.Success, string.Join("; ", sent.Errors));
        Assert.Equal(committedAfterApply + 1, await fx.Db.Notifications.AsNoTracking().CountAsync());
    }

    [Fact]
    public async Task Rollback_WritesNoNotificationAndDoesNotSignal()
    {
        var connectionString = $"Data Source=recruitment-rollback-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        var interceptor = new FailNotificationInsertInterceptor();
        await using var fx = await TestFixture.CreateAsync(
            services => services.AddDbContext<ApplicationDbContext>(options => options.AddInterceptors(interceptor)),
            connectionString);
        var company = await SeedCompanyAsync(fx);
        await SeedEmployerAsync(fx, "hr@example.com", company.Id);
        var job = await SeedJobAsync(fx, company.Id);
        var (candidateUserId, _, resumeId) = await SeedCandidateAsync(fx);
        var applyPush = new RecordingBroadcaster();

        await Assert.ThrowsAsync<DbUpdateException>(() =>
            new ApplicationService(fx.Db, new FakeTimeProvider(Clock),
                NullLogger<ApplicationService>.Instance, applyPush)
                .ApplyAsync(candidateUserId, job.Id, resumeId, null));

        Assert.Empty(applyPush.UserIds);
        Assert.Equal(0, await fx.Db.Applications.CountAsync());
        Assert.Equal(0, await fx.Db.ApplicationStatusHistories.CountAsync());
        Assert.Equal(0, await fx.Db.Notifications.CountAsync());

        Detach(fx);
        var candidateId = await fx.Db.Candidates.Select(row => row.Id).SingleAsync();
        var appId = await SeedApplicationAsync(fx, job.Id, resumeId, candidateId);
        Detach(fx);
        var manualPush = new RecordingBroadcaster();
        var manualUserId = await fx.Db.Employers.Select(row => row.UserId).SingleAsync();

        await Assert.ThrowsAsync<DbUpdateException>(() =>
            Notifier(fx, manualPush).NotifyAsync(
                manualUserId,
                appId,
                new SendNotificationRequest { Title = "Will fail", Content = "No push." }));

        Assert.Empty(manualPush.UserIds);
        Assert.Equal(0, await fx.Db.Notifications.CountAsync());
    }

    [Fact]
    public async Task Apply_SecondSaveFailure_DetachesOwnedRowsBeforeLaterSave()
    {
        var connectionString = $"Data Source=apply-cleanup-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        var interceptor = new FailSecondApplySaveInterceptor(new DbUpdateException("Notification insert failed."));
        await using var fx = await TestFixture.CreateAsync(
            services => services.AddDbContext<ApplicationDbContext>(options => options.AddInterceptors(interceptor)),
            connectionString);
        var company = await SeedCompanyAsync(fx);
        var owner = await SeedEmployerAsync(fx, "hr@example.com", company.Id);
        var job = await SeedJobAsync(fx, company.Id);
        var (candidateUserId, _, resumeId) = await SeedCandidateAsync(fx);
        interceptor.UnrelatedUserId = owner;
        var push = new RecordingBroadcaster();

        await Assert.ThrowsAsync<DbUpdateException>(() =>
            new ApplicationService(fx.Db, new FakeTimeProvider(Clock),
                NullLogger<ApplicationService>.Instance, push)
                .ApplyAsync(candidateUserId, job.Id, resumeId, null));

        Assert.True(interceptor.Fired);
        Assert.Empty(push.UserIds);
        Assert.DoesNotContain(fx.Db.ChangeTracker.Entries<Notification>(),
            entry => entry.State == EntityState.Added
                && entry.Entity.Kind == NotificationKinds.ApplicationSubmitted);
        Assert.Contains(fx.Db.ChangeTracker.Entries<Notification>(),
            entry => ReferenceEquals(entry.Entity, interceptor.UnrelatedNote)
                && entry.State == EntityState.Added);

        // A later unrelated save on the same context must not insert phantom apply rows.
        await fx.Db.SaveChangesAsync();

        Assert.Empty(await fx.Db.Applications.AsNoTracking().ToListAsync());
        Assert.Empty(await fx.Db.ApplicationStatusHistories.AsNoTracking().ToListAsync());
        var notes = await fx.Db.Notifications.AsNoTracking().ToListAsync();
        Assert.Equal(interceptor.UnrelatedNote!.Id, Assert.Single(notes).Id);
        Assert.Equal(NotificationKinds.EmployerMessage, notes[0].Kind);
        Assert.Empty(push.UserIds);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Apply_GenericOrCancelFailure_DetachesOwnedRowsBeforeLaterSave(bool cancel)
    {
        var connectionString = $"Data Source=apply-cleanup-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        Exception failure = cancel
            ? new OperationCanceledException()
            : new InvalidOperationException("Save failed.");
        var interceptor = new FailSecondApplySaveInterceptor(failure);
        await using var fx = await TestFixture.CreateAsync(
            services => services.AddDbContext<ApplicationDbContext>(options => options.AddInterceptors(interceptor)),
            connectionString);
        var company = await SeedCompanyAsync(fx);
        var owner = await SeedEmployerAsync(fx, "hr@example.com", company.Id);
        var job = await SeedJobAsync(fx, company.Id);
        var (candidateUserId, _, resumeId) = await SeedCandidateAsync(fx);
        interceptor.UnrelatedUserId = owner;
        var push = new RecordingBroadcaster();
        var apply = new ApplicationService(fx.Db, new FakeTimeProvider(Clock),
            NullLogger<ApplicationService>.Instance, push).ApplyAsync(candidateUserId, job.Id, resumeId, null);

        if (cancel)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => apply);
        else
            await Assert.ThrowsAsync<InvalidOperationException>(() => apply);

        Assert.True(interceptor.Fired);
        Assert.Empty(push.UserIds);
        Assert.DoesNotContain(fx.Db.ChangeTracker.Entries<Notification>(),
            entry => entry.State == EntityState.Added
                && entry.Entity.Kind == NotificationKinds.ApplicationSubmitted);

        await fx.Db.SaveChangesAsync();

        Assert.Empty(await fx.Db.Applications.AsNoTracking().ToListAsync());
        Assert.Empty(await fx.Db.ApplicationStatusHistories.AsNoTracking().ToListAsync());
        Assert.Equal(interceptor.UnrelatedNote!.Id,
            Assert.Single(await fx.Db.Notifications.AsNoTracking().ToListAsync()).Id);
    }

    /// <summary>One-shot: fails the apply save that adds notifications, leaving an unrelated Added row.</summary>
    private sealed class FailSecondApplySaveInterceptor(Exception failure) : SaveChangesInterceptor
    {
        public bool Fired { get; private set; }
        public Notification? UnrelatedNote { get; private set; }
        public string? UnrelatedUserId { get; set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (!Fired && eventData.Context!.ChangeTracker.Entries<Notification>()
                    .Any(entry => entry.State == EntityState.Added
                        && entry.Entity.Kind == NotificationKinds.ApplicationSubmitted))
            {
                Fired = true;
                var unrelated = new Notification
                {
                    UserId = UnrelatedUserId!,
                    Title = "Unrelated work",
                    Content = "Unrelated work",
                    Kind = NotificationKinds.EmployerMessage,
                    IsRead = false,
                    CreatedAt = Clock.UtcDateTime
                };
                ((ApplicationDbContext)eventData.Context!).Notifications.Add(unrelated);
                UnrelatedNote = unrelated;
                throw failure;
            }
            return ValueTask.FromResult(result);
        }
    }

    private sealed class FailNotificationInsertInterceptor : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<Notification>()
                .Any(entry => entry.State == EntityState.Added))
            {
                throw new DbUpdateException("Notification insert failed.");
            }
            return ValueTask.FromResult(result);
        }
    }

    private sealed class CancelingRealtime : INotificationRealtime
    {
        public IDisposable Subscribe(string userId, Func<Task> callback) => new NoopSubscription();

        public Task PublishAsync(string userId, CancellationToken cancellationToken = default) =>
            throw new OperationCanceledException();
    }

    private sealed class NoopSubscription : IDisposable
    {
        public void Dispose() { }
    }
}
