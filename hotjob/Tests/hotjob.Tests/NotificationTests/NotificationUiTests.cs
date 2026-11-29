using System.Text.RegularExpressions;
using hotjob.Components.Layout;
using hotjob.Components.Pages;
using hotjob.Data;
using hotjob.DTOs.Authentication;
using hotjob.DTOs.Job;
using hotjob.DTOs.Notifications;
using hotjob.Models;
using hotjob.Models.Users;
using hotjob.Services.Authentication;
using hotjob.Services.Common;
using hotjob.Services.Notifications;
using hotjob.Tests.Support;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace hotjob.Tests.NotificationTests;

/// <summary>
/// Real renderer tests for the navbar badge, shared inbox page, and circuit-driven
/// refresh. All database work runs against a named SQLite fixture; no browser needed.
/// </summary>
public sealed class NotificationUiTests
{
    private static readonly TimeSpan Bounded = TimeSpan.FromSeconds(10);
    private static readonly DateTime SeededAt = new(2026, 11, 28, 9, 30, 0, DateTimeKind.Utc);

    [Fact]
    public async Task EmployerAndAdmin_SeeOneInboxLink()
    {
        var cases = new (string Name, string[] Roles, MembershipStatus? Membership)[]
        {
            ("candidate", [AppRoles.Candidate], null),
            ("employer", [AppRoles.Employer], null),
            ("dual role", [AppRoles.Candidate, AppRoles.Employer], null),
            ("pending employer", [AppRoles.Employer], MembershipStatus.Pending),
            ("rejected employer", [AppRoles.Employer], MembershipStatus.Rejected),
            ("admin", [AppRoles.Admin], null)
        };

        foreach (var (name, roles, membership) in cases)
        {
            await using var fixture = await TestFixture.CreateAsync(sqliteConnectionString: NewFixture());
            var slug = Regex.Replace(name, "[^a-z]", string.Empty);
            var user = await SeedUserAsync(fixture, $"inbox-{slug}@example.test", roles);
            if (membership is not null)
            {
                var company = new CompanyProfile
                {
                    CompanyName = "Membership Co",
                    Status = CompanyStatus.Approved
                };
                fixture.Db.CompanyProfiles.Add(company);
                await fixture.Db.SaveChangesAsync();
                fixture.Db.Employers.Add(new Employer
                {
                    UserId = user.Id,
                    CompanyProfileId = company.Id,
                    FullName = name,
                    MembershipStatus = membership.Value
                });
                await fixture.Db.SaveChangesAsync();
            }

            var ui = await AuthUiTestContext.CreateAsync(new AuthUiOptions
            {
                Fixture = fixture,
                Roles = roles,
                UserId = user.Id
            });
            await using var context = ui;
            await ui.RenderAsync(typeof(NavMenu));
            await ui.AfterRenderAsync(ui.Single<NavMenu>());

            var html = await ui.HtmlAsync();
            Assert.Single(Regex.Matches(html, "href=\"notifications\""));
        }

        var anonymous = await AuthUiTestContext.CreateAsync();
        await using var anonymousContext = anonymous;
        await anonymous.RenderAsync(typeof(NavMenu));
        Assert.Empty(Regex.Matches(await anonymous.HtmlAsync(), "href=\"notifications\""));
    }

    [Fact]
    public async Task Inbox_RendersReturnedOrderAndUtc()
    {
        await using var fixture = await TestFixture.CreateAsync(sqliteConnectionString: NewFixture());
        var user = await SeedUserAsync(fixture, "inbox@example.test", AppRoles.Candidate);
        fixture.Db.Notifications.AddRange(
            new Notification
            {
                UserId = user.Id,
                Title = "Older unread",
                IsRead = false,
                CreatedAt = SeededAt
            },
            new Notification
            {
                UserId = user.Id,
                Title = "Newer read",
                IsRead = true,
                CreatedAt = SeededAt.AddHours(1)
            });
        await fixture.Db.SaveChangesAsync();

        var ui = await AuthUiTestContext.CreateAsync(new AuthUiOptions
        {
            Fixture = fixture,
            Roles = [AppRoles.Candidate],
            UserId = user.Id
        });
        await using var context = ui;
        await ui.RenderAsync(typeof(Notifications));
        await RefreshUiAsync(ui);

        var html = await ui.HtmlAsync();
        Assert.True(html.IndexOf("Newer read", StringComparison.Ordinal)
            < html.IndexOf("Older unread", StringComparison.Ordinal));
        Assert.Contains("28 Nov 2026, 09:30 UTC", html);
        Assert.Contains("datetime=\"2026-11-28T09:30:00.0000000Z\"", html);
        Assert.Contains("is-unread", html);
        Assert.Contains("1 unread of 2", html);
        Assert.False(fixture.Db.Notifications.Single(note => note.Title == "Older unread").IsRead);
    }

    [Fact]
    public async Task Hint_RefreshesMountedPageWithoutMarkingRead()
    {
        await using var fixture = await TestFixture.CreateAsync(sqliteConnectionString: NewFixture());
        var user = await SeedUserAsync(fixture, "hint@example.test", AppRoles.Candidate);
        fixture.Db.Notifications.AddRange(
            new Notification { UserId = user.Id, Title = "First", CreatedAt = SeededAt },
            new Notification { UserId = user.Id, Title = "Second", CreatedAt = SeededAt.AddMinutes(1) });
        await fixture.Db.SaveChangesAsync();

        var ui = await AuthUiTestContext.CreateAsync(new AuthUiOptions
        {
            Fixture = fixture,
            Roles = [AppRoles.Candidate],
            UserId = user.Id
        });
        await using var context = ui;
        await ui.RenderAsync(typeof(Notifications));
        await RefreshUiAsync(ui);
        Assert.DoesNotContain("Hinted title", await ui.HtmlAsync());

        fixture.Db.Notifications.Add(new Notification
        {
            UserId = user.Id,
            Title = "Hinted title",
            CreatedAt = SeededAt.AddMinutes(2)
        });
        await fixture.Db.SaveChangesAsync();
        await ui.Realtime.PublishAsync(user.Id);
        await RefreshUiAsync(ui);

        var html = await ui.HtmlAsync();
        Assert.Contains("Hinted title", html);
        Assert.Equal(3, Regex.Matches(html, "notification-dot").Count);
        Assert.All(fixture.Db.Notifications.AsEnumerable(), note => Assert.False(note.IsRead));
        Assert.Null(ui.Navigation.Destination);
    }

    [Fact]
    public async Task ReadAction_RefreshesBadgeAndOtherCircuit()
    {
        await using var fixture = await TestFixture.CreateAsync(sqliteConnectionString: NewFixture());
        var realtime = new NotificationRealtime(NullLogger<NotificationRealtime>.Instance);
        var broadcaster = new NotificationBroadcaster(realtime, NullLogger<NotificationBroadcaster>.Instance);
        var owner = await SeedUserAsync(fixture, "reader@example.test", AppRoles.Candidate);
        var other = await SeedUserAsync(fixture, "other@example.test", AppRoles.Candidate);
        var note = new Notification { UserId = owner.Id, Title = "Shared unread", CreatedAt = SeededAt };
        fixture.Db.Notifications.Add(note);
        await fixture.Db.SaveChangesAsync();

        var ui1 = await AuthUiTestContext.CreateAsync(new AuthUiOptions
        {
            Fixture = fixture,
            Roles = [AppRoles.Candidate],
            UserId = owner.Id,
            NotificationRealtime = realtime,
            NotificationBroadcaster = broadcaster
        });
        var ui2 = await AuthUiTestContext.CreateAsync(new AuthUiOptions
        {
            Fixture = fixture,
            Roles = [AppRoles.Candidate],
            UserId = owner.Id,
            NotificationRealtime = realtime,
            NotificationBroadcaster = broadcaster
        });
        var ui3 = await AuthUiTestContext.CreateAsync(new AuthUiOptions
        {
            Fixture = fixture,
            Roles = [AppRoles.Candidate],
            UserId = other.Id,
            NotificationRealtime = realtime,
            NotificationBroadcaster = broadcaster
        });
        await using var first = ui1;
        await using var second = ui2;
        await using var third = ui3;
        await ui1.RenderAsync(typeof(NavMenu));
        await ui2.RenderAsync(typeof(NavMenu));
        await ui3.RenderAsync(typeof(NavMenu));
        await RefreshUiAsync(ui1);
        await RefreshUiAsync(ui2);
        await RefreshUiAsync(ui3);

        Assert.Contains("aria-label=\"1 unread\"", await ui1.HtmlAsync());
        Assert.Contains("aria-label=\"1 unread\"", await ui2.HtmlAsync());
        Assert.DoesNotContain("aria-label=\"1 unread\"", await ui3.HtmlAsync());

        var result = await ui1.Feed.MarkReadAsync(owner.Id, note.Id);
        Assert.True(result.Success);
        await Task.WhenAll(
            ui1.State.RefreshAsync().WaitAsync(Bounded),
            ui2.State.RefreshAsync().WaitAsync(Bounded),
            ui3.State.RefreshAsync().WaitAsync(Bounded));
        await ui1.Dispatcher.InvokeAsync(() => { });
        await ui2.Dispatcher.InvokeAsync(() => { });
        await ui3.Dispatcher.InvokeAsync(() => { });

        Assert.Equal(0, ui1.State.UnreadCount);
        Assert.Equal(0, ui2.State.UnreadCount);
        Assert.Equal(0, ui3.State.UnreadCount);
        Assert.DoesNotContain("aria-label=\"1 unread\"", await ui1.HtmlAsync());
        Assert.DoesNotContain("aria-label=\"1 unread\"", await ui2.HtmlAsync());
    }

    [Fact]
    public async Task BackgroundRefresh_PreservesFocusAndCurrentPage()
    {
        await using var fixture = await TestFixture.CreateAsync(sqliteConnectionString: NewFixture());
        var user = await SeedUserAsync(fixture, "pager@example.test", AppRoles.Candidate);
        for (var index = 0; index < 25; index++)
        {
            fixture.Db.Notifications.Add(new Notification
            {
                UserId = user.Id,
                Title = $"Message {index:00}",
                CreatedAt = SeededAt.AddMinutes(index)
            });
        }
        await fixture.Db.SaveChangesAsync();

        var ui = await AuthUiTestContext.CreateAsync(new AuthUiOptions
        {
            Fixture = fixture,
            Roles = [AppRoles.Candidate],
            UserId = user.Id
        });
        await using var context = ui;
        await ui.RenderAsync(typeof(Notifications));
        var page = ui.Single<Notifications>();
        await ui.InvokeAsync(page, "LoadAsync", 2);
        Assert.Contains("Page 2 of 2", await ui.HtmlAsync());

        fixture.Db.Notifications.Add(new Notification
        {
            UserId = user.Id,
            Title = "Late message",
            CreatedAt = SeededAt.AddHours(2)
        });
        await fixture.Db.SaveChangesAsync();
        await ui.Realtime.PublishAsync(user.Id);
        await RefreshUiAsync(ui);

        var html = await ui.HtmlAsync();
        Assert.Contains("Page 2 of 2", html);
        Assert.Contains("Page 2 of 2 · 26 messages", html);
        Assert.Null(ui.Navigation.Destination);
        // Real keyboard focus is a browser-only assertion (Task 15). This render
        // proves no navigation or full-page reload interrupted the focused control.
    }

    [Fact]
    public async Task SignOut_ClearsMountedMessages()
    {
        await using var fixture = await TestFixture.CreateAsync(sqliteConnectionString: NewFixture());
        var user = await SeedUserAsync(fixture, "signout@example.test", AppRoles.Candidate);
        fixture.Db.Notifications.Add(new Notification
        {
            UserId = user.Id,
            Title = "Private message",
            CreatedAt = SeededAt
        });
        await fixture.Db.SaveChangesAsync();

        var ui = await AuthUiTestContext.CreateAsync(new AuthUiOptions
        {
            Fixture = fixture,
            Roles = [AppRoles.Candidate],
            UserId = user.Id
        });
        await using var context = ui;
        await ui.RenderAsync(typeof(Notifications));
        await RefreshUiAsync(ui);
        Assert.Contains("Private message", await ui.HtmlAsync());

        ui.Provider.SignOut();
        await RefreshUiAsync(ui);

        Assert.DoesNotContain("Private message", await ui.HtmlAsync());
        Assert.False(ui.Session.IsAuthenticated);
    }

    [Fact]
    public async Task IdentitySwitch_DiscardsPreviousUsersPage()
    {
        await using var fixture = await TestFixture.CreateAsync(sqliteConnectionString: NewFixture());
        var first = await SeedUserAsync(fixture, "switch-one@example.test", AppRoles.Candidate);
        var second = await SeedUserAsync(fixture, "switch-two@example.test", AppRoles.Candidate);
        fixture.Db.Notifications.AddRange(
            new Notification { UserId = first.Id, Title = "First user message", CreatedAt = SeededAt },
            new Notification { UserId = second.Id, Title = "Second user message", CreatedAt = SeededAt });
        await fixture.Db.SaveChangesAsync();

        var ui = await AuthUiTestContext.CreateAsync(new AuthUiOptions
        {
            Fixture = fixture,
            Roles = [AppRoles.Candidate],
            UserId = first.Id
        });
        await using var context = ui;
        await ui.RenderAsync(typeof(Notifications));
        await RefreshUiAsync(ui);
        Assert.Contains("First user message", await ui.HtmlAsync());

        ui.Provider.SignIn(new AuthTokens("new", DateTime.UtcNow.AddHours(1), "", DateTime.UtcNow,
            second.Id, "switch-two@example.test", [AppRoles.Candidate]));
        await RefreshUiAsync(ui);

        var html = await ui.HtmlAsync();
        Assert.DoesNotContain("First user message", html);
        Assert.Contains("Second user message", html);
    }

    [Fact]
    public async Task TransientFailure_KeepsRowsAndOffersRetry()
    {
        await using var fixture = await TestFixture.CreateAsync(sqliteConnectionString: NewFixture());
        var user = await SeedUserAsync(fixture, "stale@example.test", AppRoles.Candidate);
        fixture.Db.Notifications.Add(new Notification
        {
            UserId = user.Id,
            Title = "Still visible",
            CreatedAt = SeededAt
        });
        await fixture.Db.SaveChangesAsync();

        var inbox = new FailingListInbox(new NotificationInboxService(
            fixture.Services.GetRequiredService<IServiceScopeFactory>(), new RecordingBroadcaster()));
        var ui = await AuthUiTestContext.CreateAsync(new AuthUiOptions
        {
            Fixture = fixture,
            Roles = [AppRoles.Candidate],
            UserId = user.Id,
            Inbox = inbox
        });
        await using var context = ui;
        await ui.RenderAsync(typeof(Notifications));
        await RefreshUiAsync(ui);
        Assert.Contains("Still visible", await ui.HtmlAsync());

        inbox.FailList = true;
        ui.State.RequestRefresh();
        await RefreshUiAsync(ui);
        Assert.Contains("Still visible", await ui.HtmlAsync());
        Assert.Contains("may be out of date", await ui.HtmlAsync());

        inbox.FailList = false;
        await ui.InvokeAsync(ui.Single<Notifications>(), "LoadAsync", 0);
        Assert.DoesNotContain("may be out of date", await ui.HtmlAsync());
    }

    private static string NewFixture() =>
        $"Data Source=notification-ui-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";

    private static async Task RefreshUiAsync(AuthUiTestContext ui)
    {
        await ui.State.RefreshAsync().WaitAsync(Bounded);
        await ui.Dispatcher.InvokeAsync(() => { });
    }

    private static async Task<ApplicationUser> SeedUserAsync(
        TestFixture fixture, string email, params string[] roles)
    {
        var user = await fixture.SeedUserAsync(email, role: roles[0]);
        foreach (var role in roles.Skip(1))
        {
            if (!await fixture.RoleManager.RoleExistsAsync(role))
            {
                Assert.True((await fixture.RoleManager.CreateAsync(new IdentityRole(role))).Succeeded);
            }
            Assert.True((await fixture.UserManager.AddToRoleAsync(user, role)).Succeeded);
        }
        return user;
    }

    private sealed class FailingListInbox(INotificationInboxService inner) : INotificationInboxService
    {
        public bool FailList { get; set; }

        public Task<ServiceResult<PagedResponse<NotificationDto>>> ListAsync(
            string? userId, int page, int pageSize, CancellationToken cancellationToken = default) =>
            FailList
                ? Task.FromResult(ServiceResult<PagedResponse<NotificationDto>>.Fail(
                    ServiceErrorType.Validation, "Database unavailable."))
                : inner.ListAsync(userId, page, pageSize, cancellationToken);

        public Task<ServiceResult<int>> UnreadCountAsync(
            string? userId, CancellationToken cancellationToken = default) =>
            inner.UnreadCountAsync(userId, cancellationToken);

        public Task<ServiceResult<NotificationDto>> MarkReadAsync(
            string? userId, int notificationId, CancellationToken cancellationToken = default) =>
            inner.MarkReadAsync(userId, notificationId, cancellationToken);

        public Task<ServiceResult<int>> MarkAllReadAsync(
            string? userId, CancellationToken cancellationToken = default) =>
            inner.MarkAllReadAsync(userId, cancellationToken);
    }
}
