using hotjob.Components.Pages;
using hotjob.DTOs.JobAlerts;
using hotjob.DTOs.Job;
using hotjob.DTOs.Notifications;
using hotjob.Models;
using hotjob.Data;
using hotjob.Services.Authentication;
using hotjob.Services.Common;
using hotjob.Services.Notifications;
using hotjob.Tests.Support;
using Microsoft.AspNetCore.Components;

namespace hotjob.Tests;

public sealed class JobAlertsSettingsUiTests
{
    [Fact]
    public async Task SettingsToggle_RendersCompactCheckboxWithoutLiteralRazorCode()
    {
        await using var ui = await AuthUiTestContext.CreateAsync(new AuthUiOptions
        {
            Roles = ["Candidate"],
            UserId = "candidate-1",
            JobAlertService = new StubJobAlertService()
        });
        await ui.RenderAsync(typeof(JobAlerts));

        var html = await ui.HtmlAsync();

        Assert.Contains("Receive job alerts", html);
        Assert.DoesNotContain("@if", html);
        Assert.DoesNotContain("isSavingAlerts", html);
        Assert.Contains("class=\"ja-toggle\"", html);
        Assert.Contains("type=\"checkbox\"", html);
    }

    [Fact]
    public void SettingsToggle_HasScopedCheckboxSizing()
    {
        var css = ReadSource("hotjob/wwwroot/css/JobAlerts.css");

        Assert.Contains(".ja-toggle input[type=", css);
        Assert.Contains("width: 18px", css);
    }


    private static JobAlertsPageDto FeedWith(JobAlertDto alert) =>
        new([alert], alert.IsRead ? 0 : 1, 1, 1, 20);

    private static JobAlertsPageDto EmptyFeed() =>
        new(Array.Empty<JobAlertDto>(), 0, 0, 1, 20);

    private static JobAlertDto Alert(string title, DateTime createdAt) =>
        new(1, 7, title, "Some company", false, createdAt);

    [Fact]
    public async Task RealtimeSignal_ReloadsAlertsWithoutPageReload()
    {
        var showFresh = false;
        var stub = new StubJobAlertService
        {
            FeedForUser = _ => showFresh
                ? FeedWith(Alert("Fresh alert", new DateTime(2026, 1, 1, 2, 0, 0, DateTimeKind.Utc)))
                : EmptyFeed()
        };
        await using var ui = await AuthUiTestContext.CreateAsync(new AuthUiOptions
        {
            Roles = ["Candidate"],
            UserId = "candidate-1",
            JobAlertService = stub,
            Inbox = new StubInbox()
        });
        await ui.RenderAsync(typeof(JobAlerts));
        Assert.Contains("No alerts yet", await ui.HtmlAsync());

        showFresh = true;
        await ui.Realtime.PublishAsync("candidate-1");
        await ui.WaitForHtmlAsync(html => html.Contains("Fresh alert"));
    }

    [Fact]
    public async Task IdentitySwitch_ClearsPreviousUsersAlerts()
    {
        var stub = new StubJobAlertService
        {
            FeedForUser = userId => userId == "candidate-1"
                ? FeedWith(Alert("Private alert title", new DateTime(2026, 1, 1, 2, 0, 0, DateTimeKind.Utc)))
                : EmptyFeed()
        };
        await using var ui = await AuthUiTestContext.CreateAsync(new AuthUiOptions
        {
            Roles = ["Candidate"],
            UserId = "candidate-1",
            JobAlertService = stub,
            Inbox = new StubInbox()
        });
        await ui.RenderAsync(typeof(JobAlerts));
        Assert.Contains("Private alert title", await ui.HtmlAsync());

        var second = await ui.Fixture.SeedUserAsync("second-alerts@example.test", role: AppRoles.Candidate);
        var accessToken = ui.Fixture.TokenService.CreateAccessToken(second, ["Candidate"], out var accessExpires);
        ui.Provider.SignIn(new AuthTokens(accessToken, accessExpires, "", DateTime.UtcNow,
            second.Id, second.Email!, ["Candidate"]));

        await ui.WaitForHtmlAsync(html =>
            !html.Contains("Private alert title") && html.Contains("No alerts yet"));
        Assert.DoesNotContain("Private alert title", await ui.HtmlAsync());
    }

    [Fact]
    public async Task SignOut_ClearsAlerts()
    {
        var stub = new StubJobAlertService
        {
            FeedForUser = _ => FeedWith(Alert("Private alert title", new DateTime(2026, 1, 1, 2, 0, 0, DateTimeKind.Utc)))
        };
        await using var ui = await AuthUiTestContext.CreateAsync(new AuthUiOptions
        {
            Roles = ["Candidate"],
            UserId = "candidate-1",
            JobAlertService = stub,
            Inbox = new StubInbox()
        });
        await ui.RenderAsync(typeof(JobAlerts));
        Assert.Contains("Private alert title", await ui.HtmlAsync());

        ui.Provider.SignOut();
        await ui.WaitForHtmlAsync(html => !html.Contains("Private alert title"));
    }

    [Fact]
    public async Task AlertTimestamp_RendersVietnamTimeLabel()
    {
        var stub = new StubJobAlertService
        {
            FeedForUser = _ => FeedWith(Alert("Timed alert", new DateTime(2026, 1, 1, 2, 0, 0, DateTimeKind.Utc)))
        };
        await using var ui = await AuthUiTestContext.CreateAsync(new AuthUiOptions
        {
            Roles = ["Candidate"],
            UserId = "candidate-1",
            JobAlertService = stub,
            Inbox = new StubInbox()
        });
        await ui.RenderAsync(typeof(JobAlerts));

        var html = await ui.HtmlAsync();
        Assert.Contains("Timed alert", html);
        Assert.Contains("01 Jan 2026, 09:00", html);
        // The test renderer encodes '+' as &#x2B;; a browser displays it as (UTC+7).
        Assert.Contains("Vietnam time (UTC", html);
    }

    [Fact]
    public async Task LoadFailure_DoesNotRenderRawExceptionMessage()
    {
        var stub = new StubJobAlertService
        {
            GetAlertsFailure = new Exception("MySQL server detail XYZ123")
        };
        await using var ui = await AuthUiTestContext.CreateAsync(new AuthUiOptions
        {
            Roles = ["Candidate"],
            UserId = "candidate-1",
            JobAlertService = stub,
            Inbox = new StubInbox()
        });
        await ui.RenderAsync(typeof(JobAlerts));

        var html = await ui.HtmlAsync();
        Assert.DoesNotContain("XYZ123", html);
        Assert.Contains("We could not load your job alerts. Please retry.", html);
    }


    [Fact]
    public async Task IdentitySwitchDuringInFlightLoad_DiscardsPreviousUsersFeed()
    {
        var stub = new StubJobAlertService
        {
            FeedForUser = userId => userId == "candidate-1"
                ? FeedWith(Alert("Private alert title", new DateTime(2026, 1, 1, 2, 0, 0, DateTimeKind.Utc)))
                : EmptyFeed(),
            GetAlertsStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            GetAlertsRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        await using var ui = await AuthUiTestContext.CreateAsync(new AuthUiOptions
        {
            Roles = ["Candidate"],
            UserId = "candidate-1",
            JobAlertService = stub,
            Inbox = new StubInbox()
        });

        var rendering = ui.RenderAsync(typeof(JobAlerts));
        await stub.GetAlertsStarted!.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var second = await ui.Fixture.SeedUserAsync("mid-load-second@example.test", role: AppRoles.Candidate);
        var accessToken = ui.Fixture.TokenService.CreateAccessToken(second, ["Candidate"], out var accessExpires);
        ui.Provider.SignIn(new AuthTokens(accessToken, accessExpires, "", DateTime.UtcNow,
            second.Id, second.Email!, ["Candidate"]));
        stub.GetAlertsRelease!.TrySetResult();
        await rendering;

        await ui.WaitForHtmlAsync(html =>
            !html.Contains("Private alert title") && html.Contains("No alerts yet"));
        Assert.DoesNotContain("Private alert title", await ui.HtmlAsync());
    }

    [Fact]
    public async Task RealtimeBurst_CoalescesReloads()
    {
        var showFresh = false;
        var stub = new StubJobAlertService
        {
            FeedForUser = _ => showFresh
                ? FeedWith(Alert("Fresh alert", new DateTime(2026, 1, 1, 2, 0, 0, DateTimeKind.Utc)))
                : EmptyFeed()
        };
        await using var ui = await AuthUiTestContext.CreateAsync(new AuthUiOptions
        {
            Roles = ["Candidate"],
            UserId = "candidate-1",
            JobAlertService = stub,
            Inbox = new StubInbox()
        });
        await ui.RenderAsync(typeof(JobAlerts));
        Assert.Contains("No alerts yet", await ui.HtmlAsync());
        var callsAfterInitialLoad = stub.GetAlertsCalls;

        // Hold the first burst reload in flight, then signal twice more: both extra
        // signals must collapse into a single trailing reload.
        stub.GetAlertsStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        stub.GetAlertsRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        stub.GateOnGetAlertsCall = callsAfterInitialLoad + 1;
        showFresh = true;
        await ui.Realtime.PublishAsync("candidate-1");
        await stub.GetAlertsStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await ui.Realtime.PublishAsync("candidate-1");
        await ui.Realtime.PublishAsync("candidate-1");
        await ui.Realtime.PublishAsync("candidate-1");
        await ui.Realtime.PublishAsync("candidate-1");
        await Task.Delay(200);
        stub.GetAlertsRelease.TrySetResult();

        await ui.WaitForHtmlAsync(html => html.Contains("Fresh alert"));
        // Five signals total: one gated load plus coalesced trailing reload(s) only —
        // never one load per signal.
        Assert.True(
            stub.GetAlertsCalls - callsAfterInitialLoad <= 3,
            $"Expected coalesced reloads, saw {stub.GetAlertsCalls - callsAfterInitialLoad} for 5 signals.");
    }


    [Fact]
    public async Task ToggleDuringFreshPrincipalRecheck_AfterIdentitySwitch_DoesNotWriteForPreviousUser()
    {
        var stub = new StubJobAlertService
        {
            FeedForUser = userId => userId == "candidate-1"
                ? FeedWith(Alert("Private alert title", new DateTime(2026, 1, 1, 2, 0, 0, DateTimeKind.Utc)))
                : EmptyFeed()
        };
        await using var ui = await AuthUiTestContext.CreateAsync(new AuthUiOptions
        {
            Roles = ["Candidate"],
            UserId = "candidate-1",
            JobAlertService = stub,
            Inbox = new StubInbox(),
            GateAuthStateReads = true
        });
        await ui.RenderAsync(typeof(JobAlerts));
        Assert.Contains("Private alert title", await ui.HtmlAsync());
        Assert.Contains("Receive job alerts", await ui.HtmlAsync());

        var gated = Assert.IsType<GatedAuthStateProvider>(ui.GatedAuthProvider);
        gated.Arm();
        var toggling = ui.InvokeAsync(
            ui.Single<JobAlerts>(), "ToggleJobAlertsAsync", new ChangeEventArgs { Value = false });
        await gated.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var second = await ui.Fixture.SeedUserAsync("toggle-second@example.test", role: AppRoles.Candidate);
        var accessToken = ui.Fixture.TokenService.CreateAccessToken(second, ["Candidate"], out var accessExpires);
        ui.Provider.SignIn(new AuthTokens(accessToken, accessExpires, "", DateTime.UtcNow,
            second.Id, second.Email!, ["Candidate"]));
        gated.Release.TrySetResult();
        await toggling;

        Assert.Equal(0, stub.SetEnabledCalls);
        await ui.WaitForHtmlAsync(html =>
            !html.Contains("Private alert title") && html.Contains("No alerts yet"));
        Assert.DoesNotContain("Job alerts turned off.", await ui.HtmlAsync());
    }

    [Fact]
    public async Task MarkAllReadDuringFreshPrincipalRecheck_AfterIdentitySwitch_DoesNotWriteForPreviousUser()
    {
        var stub = new StubJobAlertService
        {
            FeedForUser = userId => userId == "candidate-1"
                ? FeedWith(Alert("Private alert title", new DateTime(2026, 1, 1, 2, 0, 0, DateTimeKind.Utc)))
                : EmptyFeed()
        };
        await using var ui = await AuthUiTestContext.CreateAsync(new AuthUiOptions
        {
            Roles = ["Candidate"],
            UserId = "candidate-1",
            JobAlertService = stub,
            Inbox = new StubInbox(),
            GateAuthStateReads = true
        });
        await ui.RenderAsync(typeof(JobAlerts));
        Assert.Contains("Private alert title", await ui.HtmlAsync());
        Assert.Contains("Mark all as read", await ui.HtmlAsync());

        var gated = Assert.IsType<GatedAuthStateProvider>(ui.GatedAuthProvider);
        gated.Arm();
        var marking = ui.InvokeAsync(ui.Single<JobAlerts>(), "MarkAllReadAsync");
        await gated.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var second = await ui.Fixture.SeedUserAsync("markread-second@example.test", role: AppRoles.Candidate);
        var accessToken = ui.Fixture.TokenService.CreateAccessToken(second, ["Candidate"], out var accessExpires);
        ui.Provider.SignIn(new AuthTokens(accessToken, accessExpires, "", DateTime.UtcNow,
            second.Id, second.Email!, ["Candidate"]));
        gated.Release.TrySetResult();
        await marking;

        Assert.Equal(0, stub.MarkAllReadCalls);
        await ui.WaitForHtmlAsync(html =>
            !html.Contains("Private alert title") && html.Contains("No alerts yet"));
        Assert.DoesNotContain("marked as read", await ui.HtmlAsync());
    }

    private sealed class StubInbox : INotificationInboxService
    {
        public Task<ServiceResult<PagedResponse<NotificationDto>>> ListAsync(
            string? userId, int page, int pageSize, CancellationToken cancellationToken = default) =>
            Task.FromResult(ServiceResult<PagedResponse<NotificationDto>>.Ok(new PagedResponse<NotificationDto>()));

        public Task<ServiceResult<int>> UnreadCountAsync(
            string? userId, CancellationToken cancellationToken = default) =>
            Task.FromResult(ServiceResult<int>.Ok(0));

        public Task<ServiceResult<NotificationDto>> MarkReadAsync(
            string? userId, int notificationId, CancellationToken cancellationToken = default) =>
            Task.FromResult(ServiceResult<NotificationDto>.Ok(
                new NotificationDto(notificationId, "title", null, false, default, null)));

        public Task<ServiceResult<int>> MarkAllReadAsync(
            string? userId, CancellationToken cancellationToken = default) =>
            Task.FromResult(ServiceResult<int>.Ok(0));
    }

    private static string ReadSource(string relativePath)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "hotjob.slnx")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        return File.ReadAllText(Path.Combine(directory.FullName, relativePath));
    }
}
