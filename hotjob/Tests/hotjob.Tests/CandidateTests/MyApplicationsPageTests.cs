using System.Reflection;
using hotjob.Components.Pages;
using hotjob.Data;
using hotjob.DTOs.Candidate;
using hotjob.Models;
using hotjob.Models.Application;
using hotjob.Models.Job;
using hotjob.Models.Resume;
using hotjob.Models.Users;
using hotjob.Services.Authentication;
using hotjob.Services.Candidate;
using hotjob.Services.Common;
using hotjob.Services.Notifications;
using hotjob.Tests.Support;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.HtmlRendering.Infrastructure;
using Microsoft.AspNetCore.Components.Web.HtmlRendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace hotjob.Tests.CandidateTests;

/// <summary>
/// Renders the real My Applications page against SQLite and drives its private
/// handlers, matching the existing Premium/Profile page-test pattern.
/// </summary>
public sealed class MyApplicationsPageTests
{
    [Fact]
    public async Task Render_ShowsFirstPageWithPagerAndTotals()
    {
        await using var ui = await MyApplicationsPage.CreateAsync(applicationCount: 25);

        var html = await ui.HtmlAsync();

        Assert.Contains("Page 1 of 3", html);
        Assert.Contains("Showing 1–10 of 25", html);
        Assert.Contains("Job 24", html);
        Assert.DoesNotContain("Job 14", html);
    }

    [Fact]
    public async Task ChangePage_ShowsRequestedSlice()
    {
        await using var ui = await MyApplicationsPage.CreateAsync(applicationCount: 25);

        await ui.InvokeAsync("ChangePageAsync", 2);
        var html = await ui.HtmlAsync();

        Assert.Contains("Page 2 of 3", html);
        Assert.Contains("Showing 11–20 of 25", html);
        Assert.Contains("Job 14", html);
        Assert.DoesNotContain("Job 24", html);
    }

    [Fact]
    public async Task WithdrawOnlyItemOnLastPage_ReturnsToPreviousPage()
    {
        await using var ui = await MyApplicationsPage.CreateAsync(applicationCount: 21);
        await ui.SetStatusGroupAsync("active");
        await ui.InvokeAsync("ChangePageAsync", 3);

        Assert.Contains("Page 3 of 3", await ui.HtmlAsync());

        await ui.InvokeAsync("WithdrawAsync", ui.ApplicationIds[0]);
        var html = await ui.HtmlAsync();

        Assert.Contains("Page 2 of 2", html);
        Assert.Contains("Showing 11–20 of 20", html);
        Assert.DoesNotContain("Page 3 of", html);
    }

    [Fact]
    public async Task Render_NoApplications_ShowsEmptyState()
    {
        await using var ui = await MyApplicationsPage.CreateAsync(applicationCount: 0);

        var html = await ui.HtmlAsync();

        Assert.Contains("No applications yet", html);
        Assert.DoesNotContain("Page 1 of", html);
    }

    [Fact]
    public async Task MyApplications_InterviewTimeIsVietnamTime()
    {
        await using var ui = await MyApplicationsPage.CreateAsync(
            applicationCount: 1,
            interviewAt: new DateTime(2026, 12, 1, 10, 30, 0, DateTimeKind.Utc));

        var html = await ui.HtmlAsync();

        // Razor HTML-encodes '+' as &#x2B; in rendered markup.
        Assert.Contains("Tue 01 Dec, 17:30 Vietnam time (UTC&#x2B;7)", html);
        Assert.DoesNotContain("Tue 01 Dec, 10:30 UTC", html);
    }

    [Fact]
    public async Task MyApplications_InterviewTimeVietnamRollsOverMidnight()
    {
        await using var ui = await MyApplicationsPage.CreateAsync(
            applicationCount: 1,
            interviewAt: new DateTime(2026, 12, 1, 18, 30, 0, DateTimeKind.Utc));

        var html = await ui.HtmlAsync();

        Assert.Contains("Wed 02 Dec, 01:30 Vietnam time (UTC&#x2B;7)", html);
    }

    [Fact]
    public async Task MyApplications_AppliedAtRenderedInVietnamTime()
    {
        await using var ui = await MyApplicationsPage.CreateAsync(
            applicationCount: 1,
            appliedAt: new DateTime(2026, 1, 1, 18, 30, 0, DateTimeKind.Utc));

        var html = await ui.HtmlAsync();

        Assert.Contains("02 Jan 2026", html);
        Assert.Contains("Vietnam time (UTC+7)", html);
        Assert.DoesNotContain("01 Jan 2026", html);
    }
    [Fact]
    public async Task Messages_RenderServiceOrderAndUtc()
    {
        await using var ui = await MyApplicationsPage.CreateAsync(applicationCount: 1, seedInbox: true);

        var html = await ui.HtmlAsync();

        Assert.True(html.IndexOf("Newer read", StringComparison.Ordinal)
            < html.IndexOf("Older unread", StringComparison.Ordinal));
        Assert.Contains("28 Nov 2026, 09:30 UTC", html);
        Assert.Contains("datetime=\"2026-11-28T09:30:00.0000000Z\"", html);
    }

    [Fact]
    public async Task Messages_MarkReadButtonNamesItsNotification()
    {
        await using var ui = await MyApplicationsPage.CreateAsync(applicationCount: 1, seedInbox: true);

        var html = await ui.HtmlAsync();

        Assert.Contains("aria-label=\"Mark read: Older unread\"", html);
    }

    [Fact]
    public async Task Messages_RefreshKeepsApplicationPage()
    {
        await using var ui = await MyApplicationsPage.CreateAsync(applicationCount: 25, seedInbox: true);
        await ui.InvokeAsync("ChangePageAsync", 2);
        Assert.Contains("Page 2 of 3", await ui.HtmlAsync());

        var user = ui.Fixture.Db.Users.Single(person => person.Email == "page@example.com");
        ui.Fixture.Db.Notifications.Add(new Notification
        {
            UserId = user.Id,
            Title = "Late message",
            CreatedAt = new DateTime(2026, 11, 28, 11, 0, 0, DateTimeKind.Utc)
        });
        await ui.Fixture.Db.SaveChangesAsync();
        await ui.RefreshCircuitAsync();

        var html = await ui.HtmlAsync();
        Assert.Contains("Page 2 of 3", html);
        Assert.Contains("Late message", html);
    }

    [Fact]
    public async Task Messages_FailedIdentitySwitchClearsPreviousUsersRows()
    {
        ScriptedInbox? inbox = null;
        await using var ui = await MyApplicationsPage.CreateAsync(
            applicationCount: 1,
            seedInbox: true,
            inboxFactory: fx => inbox = new ScriptedInbox(new NotificationInboxService(
                fx.Services.GetRequiredService<IServiceScopeFactory>(), new RecordingBroadcaster())));

        Assert.Contains("Older unread", await ui.HtmlAsync());

        inbox!.FailList = true;
        var second = await ui.Fixture.SeedUserAsync("switch-two@example.com");
        ui.Fixture.Db.Candidates.Add(new Candidate { UserId = second.Id, FullName = "Second Candidate" });
        await ui.Fixture.Db.SaveChangesAsync();
        var accessToken = ui.Fixture.TokenService.CreateAccessToken(second, ["Candidate"], out var accessExpires);
        ui.Provider.SignIn(new AuthTokens(accessToken, accessExpires, "", DateTime.UtcNow,
            second.Id, second.Email!, ["Candidate"]));
        await ui.WaitForHtmlAsync(html => !html.Contains("Older unread"));

        Assert.DoesNotContain("Older unread", await ui.HtmlAsync());
    }

    [Fact]
    public async Task Messages_DelayedIdentitySwitchClearsPreviousRowsFirst()
    {
        ScriptedInbox? inbox = null;
        await using var ui = await MyApplicationsPage.CreateAsync(
            applicationCount: 1,
            seedInbox: true,
            inboxFactory: fx => inbox = new ScriptedInbox(new NotificationInboxService(
                fx.Services.GetRequiredService<IServiceScopeFactory>(), new RecordingBroadcaster()))
            {
                ListStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
                ListGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
            });
        Assert.Contains("Older unread", await ui.HtmlAsync());

        var second = await ui.Fixture.SeedUserAsync("delay-two@example.com");
        ui.Fixture.Db.Candidates.Add(new Candidate { UserId = second.Id, FullName = "Second Candidate" });
        ui.Fixture.Db.Notifications.Add(new Notification
        {
            UserId = second.Id,
            Title = "Second user message",
            CreatedAt = new DateTime(2026, 11, 28, 9, 30, 0, DateTimeKind.Utc)
        });
        await ui.Fixture.Db.SaveChangesAsync();

        inbox!.HoldList = true;
        var accessToken = ui.Fixture.TokenService.CreateAccessToken(second, ["Candidate"], out var accessExpires);
        ui.Provider.SignIn(new AuthTokens(accessToken, accessExpires, "", DateTime.UtcNow,
            second.Id, second.Email!, ["Candidate"]));
        try
        {
            await inbox!.ListStarted!.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await ui.WaitForHtmlAsync(html => !html.Contains("Older unread"));
        }
        finally
        {
            inbox!.ListGate!.TrySetResult();
        }

        inbox!.HoldList = false;
        await ui.RefreshCircuitAsync();
        await ui.Realtime.PublishAsync(second.Id);
        await ui.WaitForHtmlAsync(html => html.Contains("Second user message"));
    }

    [Fact]
    public async Task Messages_DisabledAccountClearsImmediately()
    {
        await using var ui = await MyApplicationsPage.CreateAsync(applicationCount: 1, seedInbox: true);
        Assert.Contains("Older unread", await ui.HtmlAsync());

        var user = ui.Fixture.Db.Users.Single(person => person.Email == "page@example.com");
        user.IsActive = false;
        await ui.Fixture.Db.SaveChangesAsync();
        await ui.Realtime.PublishAsync(user.Id);
        await ui.State.RefreshAsync().WaitAsync(TimeSpan.FromSeconds(10));
        await ui.BarrierAsync();

        Assert.Empty(ui.Messages);
        Assert.Null(ui.State.UserId);
    }

    [Fact]
    public async Task Messages_CountSuccessAndListFailure_UseAuthoritativeCount()
    {
        ScriptedInbox? inbox = null;
        await using var ui = await MyApplicationsPage.CreateAsync(
            applicationCount: 1,
            seedInbox: true,
            inboxFactory: fx => inbox = new ScriptedInbox(new NotificationInboxService(
                fx.Services.GetRequiredService<IServiceScopeFactory>(), new RecordingBroadcaster()))
            {
                CountOverride = 7,
                FailList = true
            });
        await ui.RefreshCircuitAsync();

        Assert.Contains("7 unread", await ui.HtmlAsync());
        Assert.Contains("may be out of date", await ui.HtmlAsync());
    }

    [Fact]
    public async Task Messages_CountFailureListSuccess_SharesStale()
    {
        ScriptedInbox? inbox = null;
        await using var ui = await MyApplicationsPage.CreateAsync(
            applicationCount: 1,
            seedInbox: true,
            inboxFactory: fx => inbox = new ScriptedInbox(new NotificationInboxService(
                fx.Services.GetRequiredService<IServiceScopeFactory>(), new RecordingBroadcaster())));
        Assert.DoesNotContain("may be out of date", await ui.HtmlAsync());

        inbox!.FailCount = true;
        var user = ui.Fixture.Db.Users.Single(person => person.Email == "page@example.com");
        await ui.Realtime.PublishAsync(user.Id);
        await ui.WaitForHtmlAsync(html => html.Contains("may be out of date"));

        Assert.Contains("Older unread", await ui.HtmlAsync());
    }

    [Fact]
    public async Task Messages_RetryDrainsSharedCountAndClearsStale()
    {
        ScriptedInbox? inbox = null;
        await using var ui = await MyApplicationsPage.CreateAsync(
            applicationCount: 1,
            seedInbox: true,
            inboxFactory: fx => inbox = new ScriptedInbox(new NotificationInboxService(
                fx.Services.GetRequiredService<IServiceScopeFactory>(), new RecordingBroadcaster())));
        inbox!.FailCount = true;
        var user = ui.Fixture.Db.Users.Single(person => person.Email == "page@example.com");
        await ui.Realtime.PublishAsync(user.Id);
        await ui.WaitForHtmlAsync(html => html.Contains("may be out of date"));

        inbox.FailCount = false;
        await ui.InvokeAsync("RetryNotificationsAsync");

        var html = await ui.HtmlAsync();
        Assert.Contains("1 unread", html);
        Assert.DoesNotContain("may be out of date", html);
    }

    [Fact]
    public async Task Messages_EncodedPayloadIsNotRenderedAsMarkup()
    {
        await using var ui = await MyApplicationsPage.CreateAsync(applicationCount: 1);
        var user = ui.Fixture.Db.Users.Single(person => person.Email == "page@example.com");
        ui.Fixture.Db.Notifications.Add(new Notification
        {
            UserId = user.Id,
            Title = "<script>alert(1)</script>&Co",
            Content = "<b>bold</b>",
            CreatedAt = new DateTime(2026, 11, 28, 9, 30, 0, DateTimeKind.Utc)
        });
        await ui.Fixture.Db.SaveChangesAsync();
        await ui.RefreshCircuitAsync();

        var html = await ui.HtmlAsync();
        Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt;&amp;Co", html);
        Assert.Contains("&lt;b&gt;bold&lt;/b&gt;", html);
        Assert.DoesNotContain("<script>alert(1)</script>", html);
    }

    private sealed class MyApplicationsPage(
        TestFixture fixture,
        ServiceProvider services,
        PageRenderer renderer,
        HtmlRootComponent root,
        PageActivator activator,
        int[] applicationIds) : IAsyncDisposable
    {
        public int[] ApplicationIds => applicationIds;
        public TestFixture Fixture => fixture;
        public HotJobAuthStateProvider Provider => services.GetRequiredService<HotJobAuthStateProvider>();
        public INotificationRealtime Realtime => services.GetRequiredService<INotificationRealtime>();
        public NotificationCircuitState State => services.GetRequiredService<NotificationCircuitState>();
        public List<MyNotificationDto> Messages => (List<MyNotificationDto>)typeof(MyApplications)
            .GetField("notifications", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(Page)!;
        private MyApplications Page => activator.Page!;

        public static async Task<MyApplicationsPage> CreateAsync(
            int applicationCount,
            DateTime? interviewAt = null,
            DateTime? appliedAt = null,
            bool seedInbox = false,
            Func<TestFixture, INotificationInboxService>? inboxFactory = null)
        {
            var fixture = await TestFixture.CreateAsync();
            var user = await fixture.SeedUserAsync("page@example.com", "Str0ng!Pass1", AppRoles.Candidate);
            var candidate = new Candidate { UserId = user.Id, FullName = "Page Candidate" };
            fixture.Db.Candidates.Add(candidate);
            await fixture.Db.SaveChangesAsync();
            var ids = await SeedApplicationsAsync(fixture, candidate.Id, applicationCount, appliedAt);
            if (interviewAt is { } date)
            {
                fixture.Db.Interviews.Add(new Interview
                {
                    ApplicationId = ids[0],
                    InterviewDate = date,
                    InterviewType = InterviewType.Online
                });
            }
            if (seedInbox)
            {
                fixture.Db.Notifications.AddRange(
                    new Notification
                    {
                        UserId = user.Id,
                        Title = "Older unread",
                        CreatedAt = new DateTime(2026, 11, 28, 9, 30, 0, DateTimeKind.Utc)
                    },
                    new Notification
                    {
                        UserId = user.Id,
                        Title = "Newer read",
                        IsRead = true,
                        CreatedAt = new DateTime(2026, 11, 28, 10, 0, 0, DateTimeKind.Utc)
                    });
            }
            await fixture.Db.SaveChangesAsync();

            var session = new AuthSession();
            session.SetTokens(new AuthTokens(
                "test-access", DateTime.UtcNow.AddHours(1), "", DateTime.UtcNow,
                user.Id, "page@example.com", ["Candidate"]));

            var collection = new ServiceCollection();
            collection.AddLogging();
            collection.AddAuthorizationCore();
            collection.AddCascadingAuthenticationState();
            collection.AddSingleton(session);
            collection.AddSingleton<hotjob.Services.Authentication.ITokenService>(fixture.TokenService);
            collection.AddSingleton<HotJobAuthStateProvider>();
            collection.AddSingleton<AuthenticationStateProvider>(
                s => s.GetRequiredService<HotJobAuthStateProvider>());
            var inbox = inboxFactory?.Invoke(fixture) ?? new NotificationInboxService(
                fixture.Services.GetRequiredService<IServiceScopeFactory>(),
                new RecordingBroadcaster());
            collection.AddSingleton<INotificationInboxService>(inbox);
            collection.AddSingleton<ICandidateService>(new CandidateService(fixture.Db, inbox));
            collection.AddSingleton<CircuitDbGate>();
            collection.AddSingleton<NotificationFeed>();
            collection.AddSingleton<INotificationRealtime>(
                new NotificationRealtime(NullLogger<NotificationRealtime>.Instance));
            collection.AddSingleton(TimeProvider.System);
            collection.AddScoped<NotificationCircuitState>();
            collection.AddSingleton<IApplicationService>(new ApplicationService(
                fixture.Db, TimeProvider.System, NullLogger<ApplicationService>.Instance));
            var activator = new PageActivator();
            collection.AddSingleton<IComponentActivator>(activator);
            collection.AddSingleton<NavigationManager>(new PageNavigation());
            var services = collection.BuildServiceProvider();
            var renderer = new PageRenderer(services, services.GetRequiredService<ILoggerFactory>());
            var root = await renderer.Dispatcher.InvokeAsync(
                () => renderer.BeginRenderingComponent(typeof(MyApplications), ParameterView.Empty));
            var page = new MyApplicationsPage(fixture, services, renderer, root, activator, ids);
            await page.SettleAsync();
            return page;
        }

        public Task<string> HtmlAsync() => renderer.Dispatcher.InvokeAsync(root.ToHtmlString);

        public async Task SetStatusGroupAsync(string group)
        {
            await renderer.Dispatcher.InvokeAsync(() =>
            {
                var query = (MyApplicationsQuery)typeof(MyApplications)
                    .GetField("query", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .GetValue(Page)!;
                query.StatusGroup = group;
            });
            await InvokeAsync("ApplyFiltersAsync");
        }

        public async Task InvokeAsync(string name, params object?[]? args)
        {
            await renderer.Dispatcher.InvokeAsync(async () =>
            {
                var method = typeof(MyApplications)
                    .GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!;
                await (Task)method.Invoke(Page, args)!;
                typeof(ComponentBase)
                    .GetMethod("StateHasChanged", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(Page, null);
            });
            await SettleAsync();
        }

        public Task SettleAsync() => root.QuiescenceTask.WaitAsync(TimeSpan.FromSeconds(10));

        public Task BarrierAsync() => renderer.Dispatcher.InvokeAsync(() => { });

        public async Task RefreshCircuitAsync()
        {
            await State.RefreshAsync().WaitAsync(TimeSpan.FromSeconds(10));
            await renderer.Dispatcher.InvokeAsync(() => { });
            await SettleAsync();
        }

        public async Task WaitForHtmlAsync(Func<string, bool> predicate, TimeSpan? timeout = null)
        {
            var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(10));
            while (true)
            {
                using var watch = new ChangeWatcher(State);
                await renderer.Dispatcher.InvokeAsync(() => { });
                var html = await HtmlAsync();
                if (predicate(html)) return;

                var remaining = deadline - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero)
                    throw new TimeoutException("Rendered effect did not appear before the deadline.");

                await watch.Task.WaitAsync(remaining);
                await renderer.Dispatcher.InvokeAsync(() => { });
            }
        }

        private sealed class ChangeWatcher : IDisposable
        {
            private readonly NotificationCircuitState state;
            private readonly TaskCompletionSource changed =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            public ChangeWatcher(NotificationCircuitState state)
            {
                this.state = state;
                state.Changed += OnChanged;
            }

            public Task Task => changed.Task;

            private void OnChanged() => changed.TrySetResult();

            public void Dispose() => state.Changed -= OnChanged;
        }

        public async ValueTask DisposeAsync()
        {
            await ((IAsyncDisposable)renderer).DisposeAsync();
            await services.DisposeAsync();
            await fixture.DisposeAsync();
        }

        private static async Task<int[]> SeedApplicationsAsync(
            TestFixture fixture, int candidateId, int count, DateTime? appliedAt = null)
        {
            var company = new CompanyProfile { CompanyName = "Page Co", Status = CompanyStatus.Approved };
            fixture.Db.CompanyProfiles.Add(company);
            await fixture.Db.SaveChangesAsync();
            var resume = new Resume { CandidateId = candidateId, Title = "CV" };
            fixture.Db.Resumes.Add(resume);
            await fixture.Db.SaveChangesAsync();

            var ids = new int[count];
            for (var index = 0; index < count; index++)
            {
                var job = new JobPosting
                {
                    CompanyProfileId = company.Id,
                    Title = $"Job {index}",
                    Description = "d",
                    Status = JobStatus.Published
                };
                fixture.Db.JobPostings.Add(job);
                await fixture.Db.SaveChangesAsync();

                var application = new Application
                {
                    JobPostingId = job.Id,
                    ResumeId = resume.Id,
                    CandidateId = candidateId,
                    CurrentStatus = ApplicationStatus.Pending,
                    AppliedAt = appliedAt ?? DateTime.UtcNow.AddMinutes(index)
                };
                fixture.Db.Applications.Add(application);
                await fixture.Db.SaveChangesAsync();
                ids[index] = application.Id;
            }

            return ids;
        }
    }

    private sealed class PageActivator : IComponentActivator
    {
        public MyApplications? Page { get; private set; }

        public IComponent CreateInstance(Type type)
        {
            var component = (IComponent)Activator.CreateInstance(type)!;
            if (component is MyApplications page)
            {
                Page = page;
            }
            return component;
        }
    }

    private sealed class PageRenderer(IServiceProvider services, ILoggerFactory loggerFactory)
        : StaticHtmlRenderer(services, loggerFactory)
    {
        protected override IComponent ResolveComponentForRenderMode(
            Type componentType, int? parentComponentId, IComponentActivator componentActivator,
            IComponentRenderMode renderMode) => componentActivator.CreateInstance(componentType);
    }

    private sealed class PageNavigation : NavigationManager
    {
        public PageNavigation() => Initialize("http://localhost/", "http://localhost/my-applications");
        protected override void NavigateToCore(string uri, bool forceLoad) { }
    }
}
