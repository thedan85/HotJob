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
