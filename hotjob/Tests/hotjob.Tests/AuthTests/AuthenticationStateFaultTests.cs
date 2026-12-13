using System.Collections.Concurrent;
using System.Reflection;
using hotjob.Components.Pages;
using hotjob.Data;
using hotjob.Tests.Support;
using Microsoft.AspNetCore.Components.Authorization;

namespace hotjob.Tests;

/// <summary>A faulted authentication-state task must never escape the async-void handler and tear down the circuit.</summary>
public sealed class AuthenticationStateFaultTests
{
    [Fact]
    public async Task FaultedAuthenticationState_DoesNotEscapeHandler()
    {
        await using var fixture = await TestFixture.CreateAsync();
        var candidate = await MatchTestData.CreateCandidateAsync(fixture, "fault-handler@example.com");
        var ui = await AuthUiTestContext.CreateAsync(new AuthUiOptions
        {
            Fixture = fixture,
            Roles = [AppRoles.Candidate],
            UserId = candidate.Candidate.UserId
        });
        await using var context = ui;
        await ui.RenderAsync(typeof(AccountSecurity));
        Assert.Contains("Change password", await ui.HtmlAsync());

        var page = ui.Single<AccountSecurity>();
        var method = typeof(AccountSecurity).GetMethod("OnAuthenticationStateChanged",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        var faulted = Task.FromException<AuthenticationState>(new InvalidOperationException("auth state boom"));

        // async-void exceptions are posted to the captured SynchronizationContext; record any that escape.
        var escaped = new CapturingSyncContext();
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(escaped);
        try
        {
            method!.Invoke(page, [faulted]);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }

        Assert.Empty(escaped.Exceptions);
        Assert.Contains("Change password", await ui.HtmlAsync());
    }

    // Every async-void auth handler must catch all exceptions (cancellation included): nothing may escape async void.
    [Theory]
    [InlineData("Pages/AccountSecurity.razor")]
    [InlineData("Pages/JobDetail.razor")]
    [InlineData("Pages/Jobs.razor")]
    [InlineData("Pages/MyApplications.razor")]
    [InlineData("Pages/MyReviews.razor")]
    [InlineData("Pages/Premium.razor")]
    [InlineData("Pages/Profile.razor")]
    [InlineData("Pages/RecommendedJobs.razor")]
    [InlineData("Pages/SavedJobs.razor")]
    [InlineData("Pages/BecomeEmployerPage/BecomeEmployerPage.razor")]
    [InlineData("Pages/Employer/Billing.razor")]
    [InlineData("Pages/Employer/Candidates.razor")]
    [InlineData("Pages/Employer/Company.razor")]
    [InlineData("Pages/Employer/Interviews.razor")]
    [InlineData("Pages/Employer/Jobs.razor")]
    public void Handler_CatchesAllExceptions(string relativePath)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        string? source = null;
        while (dir is not null && source is null)
        {
            var candidate = Path.Combine(dir.FullName, "hotjob", "Components", relativePath.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(candidate)) source = File.ReadAllText(candidate);
            dir = dir.Parent;
        }

        if (source is null) return; // Source tree not present (packaged test run).
        var handlerAt = source.IndexOf("private async void OnAuthenticationStateChanged", StringComparison.Ordinal);
        Assert.True(handlerAt >= 0, $"{relativePath} has no async-void auth handler.");
        var handlerEnd = source.IndexOf("\n    }", handlerAt, StringComparison.Ordinal);
        Assert.True(handlerEnd > handlerAt, $"{relativePath} auth handler has no closing brace.");
        var segment = source[handlerAt..handlerEnd];
        Assert.Contains("catch (Exception)", segment);
        Assert.DoesNotContain("when (ex is not OperationCanceledException)", segment);
    }

    private sealed class CapturingSyncContext : SynchronizationContext
    {
        public ConcurrentBag<Exception> Exceptions { get; } = [];

        public override void Post(SendOrPostCallback callback, object? state)
        {
            try { callback(state); }
            catch (Exception ex) { Exceptions.Add(ex); }
        }

        public override void Send(SendOrPostCallback callback, object? state)
        {
            try { callback(state); }
            catch (Exception ex) { Exceptions.Add(ex); }
        }
    }
}
