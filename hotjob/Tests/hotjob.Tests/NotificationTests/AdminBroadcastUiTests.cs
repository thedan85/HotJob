using hotjob.Components;
using hotjob.Components.Layout;
using hotjob.Components.Pages.Admin;
using hotjob.Data;
using hotjob.DTOs.Notifications;
using hotjob.Services.Admin;
using hotjob.Services.Common;
using hotjob.Tests.Support;
using Microsoft.AspNetCore.Components;

namespace hotjob.Tests.NotificationTests;

/// <summary>
/// Real renderer tests for the admin broadcast composer. All sends go through a
/// recording IAdminBroadcastService; no HTTP loopback, browser or real database.
/// </summary>
public sealed class AdminBroadcastUiTests
{
    private static readonly TimeSpan Bounded = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task BroadcastForm_IsAdminOnlyAndValidatesLengths()
    {
        var service = new RecordingBroadcastService();
        var ui = await AuthUiTestContext.CreateAsync(new AuthUiOptions
        {
            Roles = [AppRoles.Admin],
            AdminBroadcastService = service
        });
        await using var context = ui;
        await ui.RenderAsync(typeof(AdminNotifications));
        var page = ui.Single<AdminNotifications>();

        var html = await ui.HtmlAsync();
        Assert.Contains("Broadcast notifications", html);
        Assert.Contains("Audience", html);
        Assert.Contains("Title", html);
        Assert.Contains("Content", html);
        Assert.Contains("id=\"ab-audience\"", html);
        Assert.Contains("id=\"ab-title\"", html);
        Assert.Contains("id=\"ab-content\"", html);
        Assert.Contains("maxlength=\"200\"", html);
        Assert.Contains("maxlength=\"2000\"", html);
        Assert.Contains("(required)", html);
        Assert.Contains("value=\"All\"", html);
        Assert.Contains("value=\"Candidate\"", html);
        Assert.Contains("value=\"Employer\"", html);

        Fill(ui, page, new string('T', 201), new string('C', 2001));
        await ui.InvokeAsync(page, "ConfirmAsync");
        html = await ui.HtmlAsync();
        ContainsIgnoreCase(html, "maximum length");
        Assert.Contains("200", html);
        Assert.Contains("2000", html);
        Assert.Empty(service.Calls);

        Fill(ui, page, "", "");
        await ui.InvokeAsync(page, "ConfirmAsync");
        html = await ui.HtmlAsync();
        Assert.Contains("The Title field is required.", html);
        Assert.Contains("The Content field is required.", html);
        Assert.Empty(service.Calls);

        var denied = await AuthUiTestContext.CreateAsync(new AuthUiOptions
        {
            Roles = [AppRoles.Candidate],
            AdminBroadcastService = service
        });
        await using var deniedContext = denied;
        await denied.RenderAsync(typeof(AdminNotifications));
        await denied.AfterRenderAsync(denied.Single<RedirectToLogin>());
        var deniedHtml = await denied.HtmlAsync();
        Assert.Contains("Access denied", deniedHtml);
        Assert.DoesNotContain("id=\"ab-title\"", deniedHtml);
        Assert.Empty(service.Calls);
    }

    [Fact]
    public async Task AdminNavLink_IsAdminOnlyAndInboxRemainsSingle()
    {
        foreach (var roles in new[]
        {
            new[] { AppRoles.Admin },
            new[] { AppRoles.Admin, AppRoles.Candidate },
            new[] { AppRoles.Candidate }
        })
        {
            var service = new RecordingBroadcastService();
            var ui = await AuthUiTestContext.CreateAsync(new AuthUiOptions
            {
                Roles = roles,
                AdminBroadcastService = service
            });
            await using var context = ui;
            await ui.RenderAsync(typeof(NavMenu));
            await ui.AfterRenderAsync(ui.Single<NavMenu>());
            var html = await ui.HtmlAsync();

            Assert.Equal(0, Count(html, "href=\"admin/notifications\""));
            Assert.Equal(1, Count(html, "href=\"notifications\""));

            await ui.RenderAsync(typeof(AdminNav));
            await ui.AfterRenderAsync(ui.Single<AdminNav>());
            var adminHtml = await ui.HtmlAsync();
            Assert.Equal(roles.Contains(AppRoles.Admin) ? 1 : 0,
                Count(adminHtml, "href=\"admin/notifications\""));
        }
    }

    [Fact]
    public async Task ConfirmationAndPending_PreventDuplicateSend()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new RecordingBroadcastService { Release = release.Task };
        var (ui, page, broadcasts) = await OpenAsync(service);
        await using var context = ui;

        Fill(ui, page, "Pending title", "Pending body");
        await ui.InvokeAsync(page, "ConfirmAsync");
        var confirmation = await ui.HtmlAsync();
        Assert.Contains("Confirm broadcast", confirmation);
        ContainsIgnoreCase(confirmation, "recipients receive an in-app message");
        Assert.Empty(broadcasts.Calls);

        var first = ui.InvokeAsync(page, "SendAsync");
        await service.Started.Task.WaitAsync(Bounded);
        Assert.Single(broadcasts.Calls);

        var second = ui.InvokeAsync(page, "SendAsync");
        var pending = await ui.HtmlAsync();
        Assert.Contains("aria-busy=\"true\"", pending);
        Assert.Contains("Sending", pending);
        Assert.Equal(1, ui.GetField<int>(page, "sending"));

        release.TrySetResult();
        await Task.WhenAll(first, second).WaitAsync(Bounded);
        Assert.Single(broadcasts.Calls);
        Assert.Contains("37 recipients notified", await ui.HtmlAsync());
    }

    [Fact]
    public async Task UnknownResult_RetryRetainsPayloadAndRequestId()
    {
        var service = new RecordingBroadcastService((_, attempt) => Task.FromResult(
            attempt == 1
                ? ServiceResult<BroadcastResultDto>.Fail(ServiceErrorType.Conflict,
                    "A broadcast with this RequestId is still in flight; retry with the same RequestId.")
                : ServiceResult<BroadcastResultDto>.Ok(
                    new BroadcastResultDto(11, 5, DateTime.UtcNow))));
        var (ui, page, broadcasts) = await OpenAsync(service);
        await using var context = ui;

        Fill(ui, page, "  Retry title  ", "<b>body</b>");
        await ui.InvokeAsync(page, "ConfirmAsync");
        await ui.InvokeAsync(page, "SendAsync");

        var html = await ui.HtmlAsync();
        Assert.Contains("Delivery result unknown", html);
        ContainsIgnoreCase(html, "may already have been delivered");
        Assert.Contains("role=\"status\" aria-live=\"polite\" aria-labelledby=\"ab-unknown-heading\"", html);
        Assert.DoesNotContain("role=\"alert\"", html);
        Assert.DoesNotContain("id=\"ab-title\"", html);
        Assert.Single(broadcasts.Calls);
        var first = broadcasts.Calls[0];

        // The editable DTO must not own the in-flight request: later edits are inert.
        var draft = ui.GetField<CreateBroadcastRequest>(page, "draft");
        Assert.NotNull(draft);
        draft.Title = "Changed draft title";
        draft.Content = "Changed draft content";
        draft.Audience = AppRoles.Candidate;

        await ui.InvokeAsync(page, "RetryAsync");

        Assert.Equal(2, broadcasts.Calls.Count);
        var retry = broadcasts.Calls[1];
        Assert.NotEqual(Guid.Empty, retry.RequestId);
        Assert.Equal(first.RequestId, retry.RequestId);
        Assert.Equal("Retry title", retry.Title);
        Assert.Equal("<b>body</b>", retry.Content);
        Assert.Equal("All", retry.Audience);
        Assert.Contains("5 recipients notified", await ui.HtmlAsync());
    }

    [Fact]
    public async Task Success_ShowsCommittedCountAndNewIntentUsesNewKey()
    {
        var (ui, page, broadcasts) = await OpenAsync();
        await using var context = ui;

        Fill(ui, page, "First title", "First body");
        await ui.InvokeAsync(page, "ConfirmAsync");
        var firstKey = Key(ui, page);
        await ui.InvokeAsync(page, "SendAsync");

        Assert.Single(broadcasts.Calls);
        Assert.Contains("37 recipients notified", await ui.HtmlAsync());

        await ui.InvokeAsync(page, "AskNewIntent");
        var warning = await ui.HtmlAsync();
        ContainsIgnoreCase(warning, "sends a second message");
        Assert.Equal(firstKey, Key(ui, page));
        Assert.Single(broadcasts.Calls);

        await ui.InvokeAsync(page, "ConfirmNewIntent");
        Assert.Contains("id=\"ab-title\"", await ui.HtmlAsync());

        Fill(ui, page, "Second title", "Second body");
        await ui.InvokeAsync(page, "ConfirmAsync");
        var secondKey = Key(ui, page);
        await ui.InvokeAsync(page, "SendAsync");

        Assert.NotEqual(firstKey, secondKey);
        Assert.Equal(2, broadcasts.Calls.Count);
        Assert.Equal(secondKey, broadcasts.Calls[1].RequestId);
        Assert.Equal("Second title", broadcasts.Calls[1].Title);
    }

    [Fact]
    public async Task UnknownNewIntent_WarnsBeforeFreshKey()
    {
        var service = new RecordingBroadcastService((_, attempt) => Task.FromResult(
            attempt == 1
                ? ServiceResult<BroadcastResultDto>.Fail(ServiceErrorType.Conflict, "Still in flight.")
                : ServiceResult<BroadcastResultDto>.Ok(
                    new BroadcastResultDto(12, 2, DateTime.UtcNow))));
        var (ui, page, broadcasts) = await OpenAsync(service);
        await using var context = ui;

        Fill(ui, page, "Original title", "Original body");
        await ui.InvokeAsync(page, "ConfirmAsync");
        var firstKey = Key(ui, page);
        await ui.InvokeAsync(page, "SendAsync");
        ContainsIgnoreCase(await ui.HtmlAsync(), "may already have been delivered");

        await ui.InvokeAsync(page, "AskNewIntent");
        var warning = await ui.HtmlAsync();
        ContainsIgnoreCase(warning, "may already have been delivered");
        ContainsIgnoreCase(warning, "duplicate message");
        Assert.Single(broadcasts.Calls);
        Assert.Equal(firstKey, Key(ui, page));

        await ui.InvokeAsync(page, "ConfirmNewIntent");
        Assert.Contains("id=\"ab-title\"", await ui.HtmlAsync());

        Fill(ui, page, "Fresh title", "Fresh body");
        await ui.InvokeAsync(page, "ConfirmAsync");
        var freshKey = Key(ui, page);
        Assert.NotEqual(firstKey, freshKey);
        Assert.Single(broadcasts.Calls);

        await ui.InvokeAsync(page, "SendAsync");
        Assert.Equal(2, broadcasts.Calls.Count);
        Assert.Equal(freshKey, broadcasts.Calls[1].RequestId);
        Assert.Equal("Fresh title", broadcasts.Calls[1].Title);
    }

    [Fact]
    public async Task ThrownSend_LeavesUnknownIntentWithSameKey()
    {
        var service = new RecordingBroadcastService((_, attempt) => attempt == 1
            ? Task.FromException<ServiceResult<BroadcastResultDto>>(
                new InvalidOperationException("transport lost"))
            : Task.FromResult(ServiceResult<BroadcastResultDto>.Ok(
                new BroadcastResultDto(13, 4, DateTime.UtcNow))));
        var (ui, page, broadcasts) = await OpenAsync(service);
        await using var context = ui;

        Fill(ui, page, "Thrown title", "Thrown body");
        await ui.InvokeAsync(page, "ConfirmAsync");
        var key = Key(ui, page);
        await ui.InvokeAsync(page, "SendAsync");

        var html = await ui.HtmlAsync();
        Assert.Contains("Delivery result unknown", html);
        ContainsIgnoreCase(html, "may already have been delivered");
        Assert.Single(broadcasts.Calls);

        await ui.InvokeAsync(page, "RetryAsync");

        Assert.Equal(2, broadcasts.Calls.Count);
        Assert.Equal(key, broadcasts.Calls[1].RequestId);
        Assert.Equal("Thrown title", broadcasts.Calls[1].Title);
        Assert.Contains("4 recipients notified", await ui.HtmlAsync());
    }

    [Fact]
    public async Task Payload_IsEncoded()
    {
        const string payload = "<script>alert(1)</script>&Co";
        var (ui, page, _) = await OpenAsync();
        await using var context = ui;

        Fill(ui, page, payload, "<b>bold</b>");
        await ui.InvokeAsync(page, "ConfirmAsync");
        var confirmation = await ui.HtmlAsync();
        Assert.Contains("Confirm broadcast", confirmation);
        Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt;&amp;Co", confirmation);
        Assert.DoesNotContain("<script>alert(1)</script>", confirmation);

        await ui.InvokeAsync(page, "SendAsync");
        var result = await ui.HtmlAsync();
        Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt;&amp;Co", result);
        Assert.Contains("&lt;b&gt;bold&lt;/b&gt;", result);
        Assert.DoesNotContain("<script>alert(1)</script>", result);
        Assert.DoesNotContain("<b>bold</b>", result);
    }

    private static async Task<(AuthUiTestContext Ui, IComponent Page, RecordingBroadcastService Service)> OpenAsync(
        RecordingBroadcastService? service = null)
    {
        var broadcasts = service ?? new RecordingBroadcastService();
        var ui = await AuthUiTestContext.CreateAsync(new AuthUiOptions
        {
            Roles = [AppRoles.Admin],
            AdminBroadcastService = broadcasts
        });
        await ui.RenderAsync(typeof(AdminNotifications));
        return (ui, ui.Single<AdminNotifications>(), broadcasts);
    }

    private static void Fill(AuthUiTestContext ui, IComponent page, string title, string content,
        string audience = "All")
    {
        var draft = ui.GetField<CreateBroadcastRequest>(page, "draft");
        Assert.NotNull(draft);
        draft.Audience = audience;
        draft.Title = title;
        draft.Content = content;
    }

    private static Guid Key(AuthUiTestContext ui, IComponent page) =>
        ui.GetField<CreateBroadcastRequest>(page, "captured")!.RequestId;

    private static int Count(string html, string fragment)
    {
        var count = 0;
        var index = 0;
        while ((index = html.IndexOf(fragment, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += fragment.Length;
        }
        return count;
    }

    private static void ContainsIgnoreCase(string actual, string expected) =>
        Assert.True(actual.Contains(expected, StringComparison.OrdinalIgnoreCase),
            $"Expected '{expected}' in rendered HTML.");

    private sealed class RecordingBroadcastService(
        Func<CreateBroadcastRequest, int, Task<ServiceResult<BroadcastResultDto>>>? respond = null)
        : IAdminBroadcastService
    {
        private readonly Func<CreateBroadcastRequest, int, Task<ServiceResult<BroadcastResultDto>>> reply =
            respond ?? ((_, _) => Task.FromResult(ServiceResult<BroadcastResultDto>.Ok(
                new BroadcastResultDto(1, 37, DateTime.UtcNow))));

        public List<CreateBroadcastRequest> Calls { get; } = [];
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task? Release { get; set; }

        public Task<ServiceResult<int>> CountRecipientsAsync(
            string? audience, int? companyId, CancellationToken cancellationToken = default) =>
            Task.FromResult(ServiceResult<int>.Ok(37));

        public async Task<ServiceResult<BroadcastResultDto>> SendAsync(
            CreateBroadcastRequest request, CancellationToken cancellationToken = default)
        {
            Calls.Add(request);
            Started.TrySetResult();
            if (Release is not null) await Release;
            return await reply(request, Calls.Count);
        }
    }
}
