using hotjob.Data;
using hotjob.Models.Users;
using Microsoft.AspNetCore.Components.Server.Circuits;
using Microsoft.EntityFrameworkCore;

namespace hotjob.Services.Authentication;

/// <summary>
/// A Blazor circuit keeps its <see cref="AuthSession"/> for as long as the tab stays open, so a
/// user disabled by an admin would otherwise keep working. This handler re-checks the account
/// periodically and signs the circuit out once the user is disabled or deleted, or once the
/// security stamp the session was signed in with has rotated (password reset, data erasure...).
/// </summary>
public sealed class AccountStatusCircuitHandler(
    AuthSession session,
    HotJobAuthStateProvider authStateProvider,
    IServiceScopeFactory scopeFactory,
    TimeProvider timeProvider,
    ILogger<AccountStatusCircuitHandler> logger) : CircuitHandler, IDisposable
{
    public static readonly TimeSpan RevalidationInterval = TimeSpan.FromMinutes(1);

    private readonly CancellationTokenSource _stopping = new();

    public override Task OnCircuitOpenedAsync(Circuit circuit, CancellationToken cancellationToken)
    {
        _ = RunAsync(_stopping.Token);
        return Task.CompletedTask;
    }

    public override Task OnCircuitClosedAsync(Circuit circuit, CancellationToken cancellationToken)
    {
        _stopping.Cancel();
        return Task.CompletedTask;
    }

    /// <summary>
    /// Checks the signed-in user once; signs the circuit out and returns <c>false</c> when the
    /// account is no longer active or its sessions were ended (security stamp rotated).
    /// Anonymous circuits return <c>true</c>.
    /// </summary>
    public async Task<bool> RevalidateAsync(CancellationToken cancellationToken)
    {
        var (tokens, snapshot) = authStateProvider.CaptureSessionTokens();
        var userId = tokens?.UserId;
        if (string.IsNullOrEmpty(userId))
            return true;

        if (timeProvider.GetUtcNow().UtcDateTime >= tokens!.AccessTokenExpiresAtUtc)
        {
            // Captured-snapshot path: never clear a session signed in after this tick began.
            if (authStateProvider.TrySignOutSession(snapshot))
                logger.LogInformation("Signing out circuit for user {UserId}: access token expired.", userId);
            return false;
        }

        // Own scope: the circuit's DbContext may be in use by a component right now.
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var account = await db.Users
            .AsNoTracking()
            .Where(user => user.Id == userId)
            .Select(user => new { user.IsActive, user.SecurityStamp })
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        var employer = await db.Employers
            .AsNoTracking()
            .Where(employer => employer.UserId == userId)
            .Select(employer => new { employer.MembershipStatus, employer.IsActive, CompanyIsActive = employer.Company.IsActive })
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        // Pending, Rejected and employer-deactivated rows are exempt: the user keeps
        // candidate access (employer actions stay guard-gated) and can reach
        // BecomeEmployer to reapply. Only a deactivated company still signs the
        // circuit out, as before.
        var employerBlocked = employer is not null && !employer.CompanyIsActive;
        if (account is { IsActive: true } && !employerBlocked && SessionStamp.Matches(tokens!.StampFingerprint, account.SecurityStamp))
            return true;

        // Snapshot-guarded: a session replaced during the DB read (even for the
        // same user, revision differs) is never cleared by this stale tick.
        if (authStateProvider.TrySignOutSession(snapshot))
        {
            logger.LogInformation("Signing out circuit for user {UserId}: account disabled or its sessions were ended.", userId);
        }

        return false;
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(RevalidationInterval, timeProvider);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                try
                {
                    await RevalidateAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // A transient DB error must not kill the loop; the next tick retries.
                    logger.LogWarning(ex, "Account status revalidation failed.");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Circuit closed.
        }
    }

    // Cancel only: the loop may still observe the token, and a timer-less CTS holds nothing to free.
    public void Dispose() => _stopping.Cancel();
}
