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
    public async Task MarkRead_ButtonNamesItsNotificationAndUnreadState()
    {
        await using var fixture = await TestFixture.CreateAsync(sqliteConnectionString: NewFixture());
        var user = await SeedUserAsync(fixture, "inbox-name@example.test", AppRoles.Candidate);
        fixture.Db.Notifications.Add(new Notification
        {
            UserId = user.Id,
            Title = "Older unread",
            IsRead = false,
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

        var html = await ui.HtmlAsync();
        Assert.Contains("aria-label=\"Mark read: Older unread\"", html);
        Assert.Contains("(unread)", html);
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
        await ui.WaitForHtmlAsync(html => html.Contains("Hinted title"));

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
        fixture.Db.Notifications.AddRange(
            note,
            new Notification { UserId = other.Id, Title = "Other one", CreatedAt = SeededAt },
            new Notification { UserId = other.Id, Title = "Other two", CreatedAt = SeededAt });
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
        Assert.Contains("aria-label=\"2 unread\"", await ui3.HtmlAsync());

        var result = await ui1.Feed.MarkReadAsync(owner.Id, note.Id);
        Assert.True(result.Success);
        // No forced refresh: only the read action's real broadcaster may cause these renders.
        await ui1.WaitForHtmlAsync(html => !html.Contains("aria-label=\"1 unread\""));
        await ui2.WaitForHtmlAsync(html => !html.Contains("aria-label=\"1 unread\""));

        Assert.Equal(0, ui1.State.UnreadCount);
        Assert.Equal(0, ui2.State.UnreadCount);
        Assert.Equal(2, ui3.State.UnreadCount);
        Assert.Contains("aria-label=\"2 unread\"", await ui3.HtmlAsync());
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
        // The new row belongs on page 1; the rendered page-2 counter is the effect.
        await ui.WaitForHtmlAsync(html => html.Contains("Page 2 of 2 · 26 messages"));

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
        await ui.WaitForHtmlAsync(html => !html.Contains("Private message"));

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

        var inbox = new ScriptedInbox(new NotificationInboxService(
            fixture.Services.GetRequiredService<IServiceScopeFactory>(), new RecordingBroadcaster()));
        var ui = await AuthUiTestContext.CreateAsync(new AuthUiOptions
        {
            Fixture = fixture,
            Roles = [AppRoles.Candidate],
            UserId = first.Id,
            Inbox = inbox
        });
        await using var context = ui;
        await ui.RenderAsync(typeof(Notifications));
        await RefreshUiAsync(ui);
        Assert.Contains("First user message", await ui.HtmlAsync());

        // B's list fails. A's private row must still disappear before the query.
        inbox.FailList = true;
        var accessToken = fixture.TokenService.CreateAccessToken(second, [AppRoles.Candidate], out var accessExpires);
        ui.Provider.SignIn(new AuthTokens(accessToken, accessExpires, "", DateTime.UtcNow,
            second.Id, second.Email!, [AppRoles.Candidate]));
        await ui.WaitForHtmlAsync(html => !html.Contains("First user message"));

        Assert.DoesNotContain("First user message", await ui.HtmlAsync());
        Assert.Contains("Database unavailable.", await ui.HtmlAsync());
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

        var inbox = new ScriptedInbox(new NotificationInboxService(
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

    [Fact]
    public async Task InboxEntry_UsesAuthoritativeCountOnMount()
    {
        await using var fixture = await TestFixture.CreateAsync(sqliteConnectionString: NewFixture());
        var user = await SeedUserAsync(fixture, "entry@example.test", AppRoles.Candidate);
        var ui = await AuthUiTestContext.CreateAsync(new AuthUiOptions
        {
            Fixture = fixture,
            Roles = [AppRoles.Candidate],
            UserId = user.Id
        });
        await using var context = ui;
        await ui.RenderAsync(typeof(NavMenu));

        // A hint was dropped after the navbar mounted; inbox entry must reconcile it.
        fixture.Db.Notifications.Add(new Notification
        {
            UserId = user.Id,
            Title = "Missed hint",
            CreatedAt = SeededAt
        });
        await fixture.Db.SaveChangesAsync();
        await ui.RenderAsync(typeof(Notifications));

        var html = await ui.HtmlAsync();
        Assert.Contains("Missed hint", html);
        Assert.Contains("1 unread of 1", html);
    }

    [Fact]
    public async Task IdentitySwitch_DelayedListClearsPreviousRowsFirst()
    {
        await using var fixture = await TestFixture.CreateAsync(sqliteConnectionString: NewFixture());
        var first = await SeedUserAsync(fixture, "delay-one@example.test", AppRoles.Candidate);
        var second = await SeedUserAsync(fixture, "delay-two@example.test", AppRoles.Candidate);
        fixture.Db.Notifications.AddRange(
            new Notification { UserId = first.Id, Title = "First user message", CreatedAt = SeededAt },
            new Notification { UserId = second.Id, Title = "Second user message", CreatedAt = SeededAt });
        await fixture.Db.SaveChangesAsync();

        var inbox = new ScriptedInbox(new NotificationInboxService(
            fixture.Services.GetRequiredService<IServiceScopeFactory>(), new RecordingBroadcaster()))
        {
            ListStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            ListGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        var ui = await AuthUiTestContext.CreateAsync(new AuthUiOptions
        {
            Fixture = fixture,
            Roles = [AppRoles.Candidate],
            UserId = first.Id,
            Inbox = inbox
        });
        await using var context = ui;
        await ui.RenderAsync(typeof(Notifications));
        await RefreshUiAsync(ui);
        Assert.Contains("First user message", await ui.HtmlAsync());

        inbox.HoldList = true;
        var accessToken = fixture.TokenService.CreateAccessToken(second, [AppRoles.Candidate], out var accessExpires);
        ui.Provider.SignIn(new AuthTokens(accessToken, accessExpires, "", DateTime.UtcNow,
            second.Id, second.Email!, [AppRoles.Candidate]));
        try
        {
            await inbox.ListStarted.Task.WaitAsync(Bounded);
            await ui.WaitForHtmlAsync(html => !html.Contains("First user message"));
            Assert.DoesNotContain("First user message", await ui.HtmlAsync());
        }
        finally
        {
            inbox.ListGate!.TrySetResult();
        }

        inbox.HoldList = false;
        await ui.Realtime.PublishAsync(second.Id);
        await ui.WaitForHtmlAsync(html => html.Contains("Second user message"));
    }

    [Fact]
    public async Task DisabledAccount_ClearsMountedMessages()
    {
        await using var fixture = await TestFixture.CreateAsync(sqliteConnectionString: NewFixture());
        var user = await SeedUserAsync(fixture, "disabled@example.test", AppRoles.Candidate);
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

        user.IsActive = false;
        await fixture.Db.SaveChangesAsync();
        await ui.Realtime.PublishAsync(user.Id);
        await ui.WaitForHtmlAsync(html => !html.Contains("Private message"));

        Assert.DoesNotContain("Private message", await ui.HtmlAsync());
        Assert.False(ui.Session.IsAuthenticated);
    }

    [Fact]
    public async Task CountSuccess_ListFailure_UsesAuthoritativeCount()
    {
        await using var fixture = await TestFixture.CreateAsync(sqliteConnectionString: NewFixture());
        var user = await SeedUserAsync(fixture, "count-ok@example.test", AppRoles.Candidate);
        var note = new Notification { UserId = user.Id, Title = "List fails", CreatedAt = SeededAt };
        fixture.Db.Notifications.Add(note);
        await fixture.Db.SaveChangesAsync();

        var inbox = new ScriptedInbox(new NotificationInboxService(
            fixture.Services.GetRequiredService<IServiceScopeFactory>(), new RecordingBroadcaster()))
        {
            CountOverride = 7,
            FailList = true
        };
        var ui = await AuthUiTestContext.CreateAsync(new AuthUiOptions
        {
            Fixture = fixture,
            Roles = [AppRoles.Candidate],
            UserId = user.Id,
            Inbox = inbox
        });
        await using var context = ui;
        await ui.RenderAsync(typeof(Notifications));

        var html = await ui.HtmlAsync();
        Assert.Contains("7 unread", html);
        Assert.Contains("Database unavailable.", html);
    }

    [Fact]
    public async Task CountFailure_ListSuccess_KeepsSharedStaleVisible()
    {
        await using var fixture = await TestFixture.CreateAsync(sqliteConnectionString: NewFixture());
        var user = await SeedUserAsync(fixture, "count-stale@example.test", AppRoles.Candidate);
        fixture.Db.Notifications.Add(new Notification
        {
            UserId = user.Id,
            Title = "Still visible",
            CreatedAt = SeededAt
        });
        await fixture.Db.SaveChangesAsync();

        var inbox = new ScriptedInbox(new NotificationInboxService(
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
        Assert.DoesNotContain("may be out of date", await ui.HtmlAsync());

        inbox.FailCount = true;
        await ui.Realtime.PublishAsync(user.Id);
        await ui.WaitForHtmlAsync(html => html.Contains("may be out of date"));

        var html = await ui.HtmlAsync();
        Assert.Contains("Still visible", html);
        Assert.Contains("may be out of date", html);
        Assert.Equal(1, ui.State.UnreadCount);
    }

    [Fact]
    public async Task FinalPageClamp_LoadsLastValidPage()
    {
        await using var fixture = await TestFixture.CreateAsync(sqliteConnectionString: NewFixture());
        var user = await SeedUserAsync(fixture, "clamp@example.test", AppRoles.Candidate);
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
        await ui.InvokeAsync(ui.Single<Notifications>(), "LoadAsync", 9);

        var html = await ui.HtmlAsync();
        Assert.Contains("Page 2 of 2", html);
        Assert.Contains("Message 00", html);
        Assert.DoesNotContain("Page 9 of", html);
    }

    [Fact]
    public async Task EncodedPayload_IsNotRenderedAsMarkup()
    {
        await using var fixture = await TestFixture.CreateAsync(sqliteConnectionString: NewFixture());
        var user = await SeedUserAsync(fixture, "encoded@example.test", AppRoles.Candidate);
        fixture.Db.Notifications.Add(new Notification
        {
            UserId = user.Id,
            Title = "<script>alert(1)</script>&Co",
            Content = "<b>bold</b>",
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

        var html = await ui.HtmlAsync();
        Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt;&amp;Co", html);
        Assert.Contains("&lt;b&gt;bold&lt;/b&gt;", html);
        Assert.DoesNotContain("<script>alert(1)</script>", html);
        Assert.DoesNotContain("<b>bold</b>", html);
    }

    [Fact]
    public async Task HeldFirstMarkRead_KeepsItsConfiguredFailureAfterLaterSettingsChange()
    {
        await using var fixture = await TestFixture.CreateAsync(sqliteConnectionString: NewFixture());
        var user = await SeedUserAsync(fixture, "held-read@example.test", AppRoles.Candidate);
        var note = new Notification { UserId = user.Id, Title = "Held", CreatedAt = SeededAt };
        fixture.Db.Notifications.Add(note);
        await fixture.Db.SaveChangesAsync();
        var inbox = new ScriptedInbox(new NotificationInboxService(
            fixture.Services.GetRequiredService<IServiceScopeFactory>(), new RecordingBroadcaster()))
        {
            HoldMarkRead = true,
            FailMarkRead = true,
            FailSecondMarkRead = false,
            MarkReadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            MarkReadGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        };

        var first = inbox.MarkReadAsync(user.Id, note.Id);
        await inbox.MarkReadStarted.Task.WaitAsync(Bounded);

        // Later-call hold and failure settings must not change this call's outcome.
        inbox.HoldMarkRead = false;
        inbox.HoldSecondMarkRead = true;
        inbox.FailMarkRead = false;
        inbox.FailSecondMarkRead = true;
        inbox.MarkReadGate!.TrySetResult();

        var outcome = await first.WaitAsync(Bounded);

        Assert.False(outcome.Success);
        Assert.Equal(ServiceErrorType.Validation, outcome.ErrorType);
    }

    [Fact]
    public async Task OldFailedAction_DoesNotOverwriteCurrentErrorOrBusyOwner()
    {
        await using var fixture = await TestFixture.CreateAsync(sqliteConnectionString: NewFixture());
        var user = await SeedUserAsync(fixture, "failed-action@example.test", AppRoles.Candidate);
        var note = new Notification { UserId = user.Id, Title = "First user message", CreatedAt = SeededAt };
        var secondNote = new Notification
        {
            UserId = user.Id,
            Title = "Second user message",
            CreatedAt = SeededAt.AddMinutes(1)
        };
        fixture.Db.Notifications.AddRange(note, secondNote);
        await fixture.Db.SaveChangesAsync();

        var inbox = new ScriptedInbox(new NotificationInboxService(
            fixture.Services.GetRequiredService<IServiceScopeFactory>(), new RecordingBroadcaster()))
        {
            HoldMarkRead = true,
            FailMarkRead = true,
            MarkReadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            MarkReadGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            SecondMarkReadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            SecondMarkReadGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        };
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
        var page = ui.Single<Notifications>();

        const string currentError = "Database unavailable.";
        ui.SetField(page, "loadError", currentError);

        var oldAction = ui.InvokeAsync(page, "MarkReadAsync", note.Id);
        Task? newAction = null;
        try
        {
            await inbox.MarkReadStarted.Task.WaitAsync(Bounded);
            inbox.HoldMarkRead = false;
            inbox.HoldSecondMarkRead = true;
            newAction = ui.InvokeAsync(page, "MarkReadAsync", secondNote.Id);

            // Release the older failure only after the newer action owns the row busy id.
            inbox.MarkReadGate!.TrySetResult();
            await oldAction.WaitAsync(Bounded);
            await inbox.SecondMarkReadStarted.Task.WaitAsync(Bounded);

            Assert.Equal(currentError, ui.GetField<string?>(page, "loadError"));
            Assert.Equal(secondNote.Id, ui.GetField<int?>(page, "markingId"));
        }
        finally
        {
            inbox.MarkReadGate!.TrySetResult();
            inbox.SecondMarkReadGate!.TrySetResult();
        }

        if (newAction is not null) await newAction.WaitAsync(Bounded);
        Assert.Null(ui.GetField<int?>(page, "markingId"));
    }

    [Fact]
    public async Task MarkAllRead_OverlappingRowAction_DoesNotStickBusyState()
    {
        await using var fixture = await TestFixture.CreateAsync(sqliteConnectionString: NewFixture());
        var user = await SeedUserAsync(fixture, "overlap@example.test", AppRoles.Candidate);
        var first = new Notification { UserId = user.Id, Title = "First", CreatedAt = SeededAt };
        fixture.Db.Notifications.AddRange(
            first,
            new Notification { UserId = user.Id, Title = "Second", CreatedAt = SeededAt.AddMinutes(1) });
        await fixture.Db.SaveChangesAsync();

        var inbox = new ScriptedInbox(new NotificationInboxService(
            fixture.Services.GetRequiredService<IServiceScopeFactory>(), new RecordingBroadcaster()))
        {
            HoldMarkAllRead = true,
            FailMarkAllRead = true,
            MarkAllReadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            MarkAllReadGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        };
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
        var page = ui.Single<Notifications>();

        var all = ui.InvokeAsync(page, "MarkAllReadAsync");
        Task? row = null;
        try
        {
            await inbox.MarkAllReadStarted.Task.WaitAsync(Bounded);
            Assert.True(ui.GetField<bool>(page, "isMarking"));

            // Queue a row click while mark-all owns the gate, then release the gate so
            // neither callback can block the other. The handler must refuse overlap.
            row = ui.InvokeAsync(page, "MarkReadAsync", first.Id);
        }
        finally
        {
            inbox.MarkAllReadGate!.TrySetResult();
        }

        if (row is not null) await row.WaitAsync(Bounded);
        await all.WaitAsync(Bounded);
        Assert.Null(ui.GetField<int?>(page, "markingId"));
        Assert.False(ui.GetField<bool>(page, "isMarking"));

        var markAllButton = Regex.Match(await ui.HtmlAsync(),
            "<button[^>]*>[\\s\\S]*?Mark all read[\\s\\S]*?</button>").Value;
        Assert.DoesNotContain("disabled", markAllButton);
        Assert.DoesNotContain("Marking…", await ui.HtmlAsync());
    }

    [Fact]
    public async Task Retry_DrainsSharedCountAndClearsStale()
    {
        await using var fixture = await TestFixture.CreateAsync(sqliteConnectionString: NewFixture());
        var user = await SeedUserAsync(fixture, "retry@example.test", AppRoles.Candidate);
        fixture.Db.Notifications.Add(new Notification
        {
            UserId = user.Id,
            Title = "Retry message",
            CreatedAt = SeededAt
        });
        await fixture.Db.SaveChangesAsync();

        var inbox = new ScriptedInbox(new NotificationInboxService(
            fixture.Services.GetRequiredService<IServiceScopeFactory>(), new RecordingBroadcaster()))
        {
            FailCount = true
        };
        var ui = await AuthUiTestContext.CreateAsync(new AuthUiOptions
        {
            Fixture = fixture,
            Roles = [AppRoles.Candidate],
            UserId = user.Id,
            Inbox = inbox
        });
        await using var context = ui;
        await ui.RenderAsync(typeof(Notifications));
        Assert.Contains("may be out of date", await ui.HtmlAsync());

        inbox.FailCount = false;
        await ui.InvokeAsync(ui.Single<Notifications>(), "RetryAsync");

        var html = await ui.HtmlAsync();
        Assert.Contains("1 unread of 1", html);
        Assert.DoesNotContain("may be out of date", html);
    }

    [Fact]
    public async Task DisposedConsumer_DiscardsLateRefresh()
    {
        await using var fixture = await TestFixture.CreateAsync(sqliteConnectionString: NewFixture());
        var user = await SeedUserAsync(fixture, "disposed@example.test", AppRoles.Candidate);
        fixture.Db.Notifications.Add(new Notification
        {
            UserId = user.Id,
            Title = "First user message",
            CreatedAt = SeededAt
        });
        await fixture.Db.SaveChangesAsync();

        var inbox = new ScriptedInbox(new NotificationInboxService(
            fixture.Services.GetRequiredService<IServiceScopeFactory>(), new RecordingBroadcaster()))
        {
            ListStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            ListGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        };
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
        var page = ui.Single<Notifications>();

        inbox.HoldList = true;
        fixture.Db.Notifications.Add(new Notification
        {
            UserId = user.Id,
            Title = "Late message",
            CreatedAt = SeededAt.AddHours(1)
        });
        await fixture.Db.SaveChangesAsync();
        await ui.Realtime.PublishAsync(user.Id);
        await inbox.ListStarted.Task.WaitAsync(Bounded);

        ((IDisposable)page).Dispose();
        inbox.ListGate!.TrySetResult();
        await ui.Dispatcher.InvokeAsync(() => { });

        Assert.DoesNotContain("Late message", await ui.HtmlAsync());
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

}
