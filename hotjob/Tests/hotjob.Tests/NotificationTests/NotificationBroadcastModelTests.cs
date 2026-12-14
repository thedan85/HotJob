using hotjob.Models;
using hotjob.Models.Application;
using hotjob.Models.Job;
using hotjob.Models.Users;
using hotjob.Tests.Support;
using Microsoft.EntityFrameworkCore;

namespace hotjob.Tests.NotificationTests;

/// <summary>
/// Relational contract for broadcast submissions and recipient copies. The legacy
/// notification index, job-alert protection, user cascade and interview default stay intact.
/// </summary>
public sealed class NotificationBroadcastModelTests
{
    private static Task<TestFixture> CreateAsync() =>
        TestFixture.CreateAsync(sqliteConnectionString:
            $"Data Source=notification-broadcast-{Guid.NewGuid():N};Mode=Memory;Cache=Shared");

    private static async Task<string> SeedUserAsync(TestFixture fx, string prefix) =>
        (await fx.SeedUserAsync($"{prefix}-{Guid.NewGuid():N}@example.com")).Id;

    private static async Task<JobPosting> SeedJobAsync(TestFixture fx)
    {
        var company = new CompanyProfile
        {
            CompanyName = $"Broadcast Co {Guid.NewGuid():N}",
            Status = CompanyStatus.Approved
        };
        fx.Db.CompanyProfiles.Add(company);
        await fx.Db.SaveChangesAsync();

        var job = new JobPosting
        {
            CompanyProfileId = company.Id,
            Title = "Backend Engineer",
            Description = "Build APIs.",
            Status = JobStatus.Published
        };
        fx.Db.JobPostings.Add(job);
        await fx.Db.SaveChangesAsync();
        return job;
    }

    private static NotificationBroadcast NewBroadcast(
        string adminUserId, Guid requestId, string audience = "All", int recipientCount = 1, string title = "News") => new()
    {
        AdminUserId = adminUserId,
        RequestId = requestId,
        Audience = audience,
        Title = title,
        Content = "Hello everyone",
        RecipientCount = recipientCount,
        CreatedAt = new DateTime(2026, 11, 29, 9, 0, 0, DateTimeKind.Utc)
    };

    private static Notification NewNotification(
        string userId,
        int? broadcastId = null,
        string? kind = null,
        string title = "Notification",
        int? relatedJobPostingId = null) => new()
    {
        UserId = userId,
        Title = title,
        Content = "Body",
        Kind = kind,
        BroadcastId = broadcastId,
        RelatedJobPostingId = relatedJobPostingId,
        IsRead = false,
        CreatedAt = new DateTime(2026, 11, 29, 9, 0, 0, DateTimeKind.Utc)
    };

    [Fact]
    public async Task BroadcastIntent_IsUniquePerAdmin()
    {
        await using var fx = await CreateAsync();
        var key = Guid.NewGuid();
        fx.Db.NotificationBroadcasts.Add(NewBroadcast("admin-a", key));
        await fx.Db.SaveChangesAsync();

        fx.Db.NotificationBroadcasts.Add(NewBroadcast("admin-a", key, title: "Duplicate"));
        await Assert.ThrowsAsync<DbUpdateException>(() => fx.Db.SaveChangesAsync());

        fx.Db.ChangeTracker.Clear();
        fx.Db.NotificationBroadcasts.Add(NewBroadcast("admin-b", key));
        fx.Db.NotificationBroadcasts.Add(NewBroadcast("admin-a", Guid.NewGuid()));
        await fx.Db.SaveChangesAsync();

        fx.Db.ChangeTracker.Clear();
        Assert.Equal(3, await fx.Db.NotificationBroadcasts.CountAsync());
    }

    [Fact]
    public async Task Recipient_IsUniquePerBroadcastButNullKeysRepeat()
    {
        await using var fx = await CreateAsync();
        var user = await SeedUserAsync(fx, "recipient");
        var broadcast = NewBroadcast("admin", Guid.NewGuid());
        fx.Db.NotificationBroadcasts.Add(broadcast);
        await fx.Db.SaveChangesAsync();

        fx.Db.Notifications.Add(NewNotification(user, broadcast.Id, NotificationKinds.AdminBroadcast));
        await fx.Db.SaveChangesAsync();

        fx.Db.Notifications.Add(NewNotification(user, broadcast.Id, NotificationKinds.AdminBroadcast, "Duplicate copy"));
        await Assert.ThrowsAsync<DbUpdateException>(() => fx.Db.SaveChangesAsync());

        fx.Db.ChangeTracker.Clear();
        // Ordinary rows keep BroadcastId null; SQLite must allow repeated null keys.
        fx.Db.Notifications.Add(NewNotification(user, kind: NotificationKinds.CompanyApproved, title: "Legacy one"));
        fx.Db.Notifications.Add(NewNotification(user, kind: NotificationKinds.CompanyApproved, title: "Legacy two"));
        // Repeated same-user, same-job events also keep the job FK null (only JobAlert sets it).
        var job = await SeedJobAsync(fx);
        fx.Db.Notifications.Add(NewNotification(user, kind: NotificationKinds.ApplicationStatusChanged, title: $"Event for {job.Title} one"));
        fx.Db.Notifications.Add(NewNotification(user, kind: NotificationKinds.ApplicationStatusChanged, title: $"Event for {job.Title} two"));
        await fx.Db.SaveChangesAsync();

        Assert.Equal(5, await fx.Db.Notifications.CountAsync());
        Assert.Equal(4, await fx.Db.Notifications.CountAsync(n => n.BroadcastId == null));
    }

    [Fact]
    public async Task LegacyAlertUniquenessAndUserCascade_ArePreserved()
    {
        await using var fx = await CreateAsync();
        var job = await SeedJobAsync(fx);
        var first = await SeedUserAsync(fx, "first");
        var second = await SeedUserAsync(fx, "second");

        fx.Db.Notifications.Add(NewNotification(
            first, kind: NotificationKinds.JobAlert, title: "Alert", relatedJobPostingId: job.Id));
        await fx.Db.SaveChangesAsync();

        fx.Db.Notifications.Add(NewNotification(
            first, kind: NotificationKinds.JobAlert, title: "Duplicate alert", relatedJobPostingId: job.Id));
        await Assert.ThrowsAsync<DbUpdateException>(() => fx.Db.SaveChangesAsync());

        fx.Db.ChangeTracker.Clear();
        var broadcast = NewBroadcast("admin", Guid.NewGuid(), recipientCount: 2);
        fx.Db.NotificationBroadcasts.Add(broadcast);
        await fx.Db.SaveChangesAsync();
        fx.Db.Notifications.Add(NewNotification(first, broadcast.Id, NotificationKinds.AdminBroadcast));
        fx.Db.Notifications.Add(NewNotification(second, broadcast.Id, NotificationKinds.AdminBroadcast));
        await fx.Db.SaveChangesAsync();

        fx.Db.ChangeTracker.Clear();
        var user = await fx.UserManager.FindByIdAsync(first);
        Assert.NotNull(user);
        var removed = await fx.UserManager.DeleteAsync(user);
        Assert.True(removed.Succeeded, string.Join("; ", removed.Errors.Select(e => e.Description)));

        fx.Db.ChangeTracker.Clear();
        Assert.False(await fx.Db.Notifications.AnyAsync(n => n.UserId == first));
        Assert.True(await fx.Db.Notifications.AnyAsync(n => n.UserId == second && n.BroadcastId == broadcast.Id));

        var submission = await fx.Db.NotificationBroadcasts.SingleAsync(x => x.Id == broadcast.Id);
        fx.Db.NotificationBroadcasts.Remove(submission);
        await Assert.ThrowsAsync<DbUpdateException>(() => fx.Db.SaveChangesAsync());

        fx.Db.ChangeTracker.Clear();
        Assert.True(await fx.Db.NotificationBroadcasts.AnyAsync(x => x.Id == broadcast.Id));
    }

    [Fact]
    public async Task JobAlertIndex_DuplicateAlertsBlocked_OtherKindsRepeatForSameJob()
    {
        await using var fx = await CreateAsync();
        var job = await SeedJobAsync(fx);
        var user = await SeedUserAsync(fx, "filter");

        fx.Db.Notifications.Add(NewNotification(
            user, kind: NotificationKinds.JobAlert, title: "Alert", relatedJobPostingId: job.Id));
        await fx.Db.SaveChangesAsync();

        fx.Db.Notifications.Add(NewNotification(
            user, kind: NotificationKinds.JobAlert, title: "Duplicate alert", relatedJobPostingId: job.Id));
        await Assert.ThrowsAsync<DbUpdateException>(() => fx.Db.SaveChangesAsync());
        fx.Db.ChangeTracker.Clear();

        // The filtered index no longer constrains other kinds for the same job.
        fx.Db.Notifications.Add(NewNotification(
            user, kind: NotificationKinds.JobReview, title: "Review one", relatedJobPostingId: job.Id));
        fx.Db.Notifications.Add(NewNotification(
            user, kind: NotificationKinds.JobReview, title: "Review two", relatedJobPostingId: job.Id));
        await fx.Db.SaveChangesAsync();

        Assert.Equal(3, await fx.Db.Notifications.CountAsync());
    }

    [Fact]
    public async Task BroadcastMetadata_IsPinned()
    {
        await using var fx = await CreateAsync();
        var model = fx.Db.Model;

        var broadcast = model.FindEntityType(typeof(NotificationBroadcast))!;
        Assert.Equal("NotificationBroadcasts", broadcast.GetTableName());
        Assert.Equal(255, broadcast.FindProperty(nameof(NotificationBroadcast.AdminUserId))!.GetMaxLength());
        Assert.False(broadcast.FindProperty(nameof(NotificationBroadcast.AdminUserId))!.IsNullable);
        Assert.Equal(20, broadcast.FindProperty(nameof(NotificationBroadcast.Audience))!.GetMaxLength());
        Assert.False(broadcast.FindProperty(nameof(NotificationBroadcast.Audience))!.IsNullable);
        Assert.Equal(200, broadcast.FindProperty(nameof(NotificationBroadcast.Title))!.GetMaxLength());
        Assert.False(broadcast.FindProperty(nameof(NotificationBroadcast.Title))!.IsNullable);
        Assert.Equal(2000, broadcast.FindProperty(nameof(NotificationBroadcast.Content))!.GetMaxLength());
        Assert.False(broadcast.FindProperty(nameof(NotificationBroadcast.Content))!.IsNullable);
        Assert.False(broadcast.FindProperty(nameof(NotificationBroadcast.RequestId))!.IsNullable);
        Assert.False(broadcast.FindProperty(nameof(NotificationBroadcast.CreatedAt))!.IsNullable);
        Assert.Contains(broadcast.GetIndexes(), i =>
            i.IsUnique &&
            i.Properties.Select(p => p.Name).SequenceEqual(["AdminUserId", "RequestId"]));

        var notification = model.FindEntityType(typeof(Notification))!;
        Assert.True(notification.FindProperty(nameof(Notification.BroadcastId))!.IsNullable);
        Assert.NotNull(notification.FindNavigation(nameof(Notification.Broadcast)));
        Assert.Contains(notification.GetIndexes(), i =>
            i.IsUnique &&
            i.Properties.Select(p => p.Name).SequenceEqual(["UserId", "BroadcastId"]));
        Assert.NotNull(notification.GetIndexes().Single(i =>
            i.Properties.Select(p => p.Name).SequenceEqual(["UserId", "CreatedAt", "Id"])));
        var jobAlertIndex = notification.GetIndexes().Single(i =>
            i.Properties.Select(p => p.Name).SequenceEqual(["UserId", "JobAlertJobKey"]));
        Assert.True(jobAlertIndex.IsUnique);
        var jobAlertKey = notification.FindProperty(nameof(Notification.JobAlertJobKey))!;
        Assert.True(jobAlertKey.IsNullable);
        var computedSql = jobAlertKey.GetComputedColumnSql() ?? string.Empty;
        Assert.Contains("CASE WHEN Kind = 'JobAlert' THEN RelatedJobPostingId ELSE NULL END", computedSql, StringComparison.Ordinal);
        Assert.Equal(DeleteBehavior.Restrict, notification.GetForeignKeys().Single(
            fk => fk.PrincipalEntityType.ClrType == typeof(NotificationBroadcast)).DeleteBehavior);
        Assert.Equal(DeleteBehavior.Cascade, notification.GetForeignKeys().Single(
            fk => fk.PrincipalEntityType.ClrType == typeof(ApplicationUser)).DeleteBehavior);

        var revision = model.FindEntityType(typeof(Interview))!.FindProperty(nameof(Interview.Revision))!;
        Assert.Equal(0L, revision.GetDefaultValue());
    }
}
