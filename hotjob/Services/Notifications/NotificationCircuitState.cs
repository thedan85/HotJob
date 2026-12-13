using hotjob.Services.Authentication;
using hotjob.Services.Common;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace hotjob.Services.Notifications;

/// <summary>
/// Per-circuit invalidation state. Signals coalesce into one serialized inbox read;
/// identity changes clear data immediately and discard in-flight reads.
/// </summary>
public sealed class NotificationCircuitState : IAsyncDisposable
{
    public static readonly TimeSpan ReconciliationInterval = TimeSpan.FromSeconds(30);

    private readonly object sync = new();
    private readonly INotificationInboxService inbox;
    private readonly INotificationRealtime realtime;
    private readonly HotJobAuthStateProvider authStateProvider;
    private readonly CircuitDbGate gate;
    private readonly TimeProvider timeProvider;
    private readonly ILogger logger;
    private readonly CancellationTokenSource stopping = new();

    private string? userId;
    private long generation;
    private int unreadCount;
    private bool isStale;
    private bool connected;
    private bool disposed;
    private bool pending;
    private bool draining;
    private TaskCompletionSource? waiters;
    private IDisposable? subscription;
    private PeriodicTimer? timer;
    private AuthSessionSnapshot? sessionSnapshot;

    public NotificationCircuitState(
        INotificationInboxService inbox,
        INotificationRealtime realtime,
        HotJobAuthStateProvider authStateProvider,
        CircuitDbGate gate,
        TimeProvider timeProvider,
        ILogger<NotificationCircuitState>? logger = null)
    {
        this.inbox = inbox;
        this.realtime = realtime;
        this.authStateProvider = authStateProvider;
        this.gate = gate;
        this.timeProvider = timeProvider;
        this.logger = logger ?? NullLogger<NotificationCircuitState>.Instance;

        authStateProvider.AuthenticationStateChanged += OnAuthenticationStateChanged;
        ApplyIdentity(refresh: false);
    }

    public string? UserId { get { lock (sync) return userId; } }
    public long Generation { get { lock (sync) return generation; } }
    public int UnreadCount { get { lock (sync) return unreadCount; } }
    public bool IsStale { get { lock (sync) return isStale; } }

    public event Action? Changed;

    /// <summary>Queues a coalesced refresh; never blocks the caller on database work.</summary>
    public void RequestRefresh()
    {
        lock (sync)
        {
            if (disposed) return;
            pending = true;
            waiters ??= NewWaiter();
        }

        Schedule();
    }

    /// <summary>Awaits the same drain that signals produce, never a second concurrent read.</summary>
    public Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        Task wait;
        lock (sync)
        {
            if (disposed) return Task.CompletedTask;
            pending = true;
            waiters ??= NewWaiter();
            wait = waiters.Task;
        }

        Schedule();
        return wait.WaitAsync(cancellationToken);
    }

    public void SetConnected(bool value)
    {
        PeriodicTimer? started = null;
        PeriodicTimer? stopped = null;
        lock (sync)
        {
            if (disposed || connected == value) return;
            connected = value;
            if (value)
            {
                started = new PeriodicTimer(ReconciliationInterval, timeProvider);
                timer = started;
            }
            else
            {
                stopped = timer;
                timer = null;
            }
        }

        if (value)
        {
            _ = ReconcileLoopAsync(started!);
            RequestRefresh();
        }
        else
        {
            stopped?.Dispose();
        }
    }

    public ValueTask DisposeAsync()
    {
        TaskCompletionSource? completion;
        lock (sync)
        {
            if (disposed) return ValueTask.CompletedTask;
            disposed = true;
            connected = false;
            completion = waiters;
            waiters = null;
        }

        stopping.Cancel();
        authStateProvider.AuthenticationStateChanged -= OnAuthenticationStateChanged;
        var activeTimer = timer;
        timer = null;
        activeTimer?.Dispose();
        DisposeSubscription();
        completion?.TrySetResult();
        return ValueTask.CompletedTask;
    }

    private void Schedule()
    {
        bool start;
        lock (sync)
        {
            if (disposed) return;
            start = !draining;
            if (start) draining = true;
        }

        if (start) _ = DrainAsync();
    }

    private async Task DrainAsync()
    {
        try
        {
            while (true)
            {
                long readGeneration;
                string? readUser;
                AuthSessionSnapshot? readSession;
                lock (sync)
                {
                    if (disposed || !pending) break;
                    pending = false;
                    readGeneration = generation;
                    readUser = userId;
                    // Stored by ApplyIdentity, so this snapshot belongs to the same
                    // generation and was captured before the async read starts.
                    readSession = sessionSnapshot;
                }

                await ReadAsync(readGeneration, readUser, readSession).ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            Log(exception, "Notification refresh loop failed.");
        }
        finally
        {
            TaskCompletionSource? completion = null;
            bool again = false;
            lock (sync)
            {
                if (!disposed && pending)
                {
                    again = true;
                }
                else
                {
                    draining = false;
                    completion = waiters;
                    waiters = null;
                }
            }

            completion?.TrySetResult();
            if (again) _ = DrainAsync();
        }
    }

    private async Task ReadAsync(
        long readGeneration, string? readUser, AuthSessionSnapshot? readSession)
    {
        if (readUser is null)
        {
            if (Matches(readGeneration))
            {
                lock (sync)
                {
                    unreadCount = 0;
                    isStale = false;
                }
            }

            RaiseChanged();
            return;
        }

        bool unauthorized = false;
        try
        {
            var result = await gate.RunAsync(
                () => inbox.UnreadCountAsync(readUser, stopping.Token)).ConfigureAwait(false);
            lock (sync)
            {
                if (disposed || readGeneration != generation) return;
                if (result.Success)
                {
                    unreadCount = result.Data;
                    isStale = false;
                }
                else if (result.ErrorType == ServiceErrorType.Unauthorized)
                {
                    unauthorized = true;
                }
                else
                {
                    // Transient failures keep the last good count visibly stale.
                    isStale = true;
                }
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception exception)
        {
            Log(exception, "Notification count refresh failed.");
            lock (sync)
            {
                if (!disposed && readGeneration == generation) isStale = true;
            }
        }

        if (unauthorized && readSession is { } captured)
        {
            // The auth provider owns its tokens. Conditional clear uses the revision
            // captured before the read, so a replacement session for the same user survives.
            var cleared = authStateProvider.TrySignOutSession(captured);
            lock (sync)
            {
                if (disposed || readGeneration != generation) return;
                if (cleared)
                {
                    unreadCount = 0;
                    isStale = false;
                    userId = null;
                    generation++;
                    DisposeSubscription();
                }
                else
                {
                    // Superseded session: the new identity owns the badge now. Keep the
                    // old count visibly stale and signal, instead of returning silently;
                    // the next reconciliation resolves it against the new snapshot.
                    isStale = true;
                }
            }
        }
        else if (unauthorized)
        {
            lock (sync)
            {
                if (disposed || readGeneration != generation) return;
                isStale = true;
            }
        }

        RaiseChanged();
    }

    private async Task ReconcileLoopAsync(PeriodicTimer timer)
    {
        try
        {
            while (await timer.WaitForNextTickAsync(stopping.Token).ConfigureAwait(false))
            {
                bool active;
                lock (sync) active = connected && !disposed;
                if (!active) break;
                RequestRefresh();
            }
        }
        catch (OperationCanceledException)
        {
            // Circuit closed.
        }
    }

    private void OnAuthenticationStateChanged(Task<AuthenticationState> task) =>
        _ = ApplyIdentityAsync(task);

    private async Task ApplyIdentityAsync(Task<AuthenticationState> task)
    {
        try
        {
            await task.ConfigureAwait(false);
            ApplyIdentity(refresh: true);
        }
        catch (Exception exception)
        {
            Log(exception, "Authentication state could not be read.");
        }
    }

    // The provider's captured session is the authoritative pair of user and revision.
    // Using the event's principal instead could pair a delayed old user with a new session.
    private void ApplyIdentity(bool refresh)
    {
        string? identity;
        long transitionGeneration = generation;
        lock (sync)
        {
            if (disposed) return;
            // Capture and apply under one lock: a delayed event cannot pair an old
            // principal with a newer session or restore a superseded revision.
            var snapshot = authStateProvider.CaptureSession();
            identity = snapshot.UserId;
            bool switched = !string.Equals(userId, identity, StringComparison.Ordinal);
            if (!switched)
            {
                // Same user: keep data and subscription, but refresh the captured revision
                // so a later Unauthorized read can still clear this exact session.
                sessionSnapshot = snapshot;
                return;
            }

            userId = identity;
            generation++;
            transitionGeneration = generation;
            sessionSnapshot = snapshot;
            unreadCount = 0;
            isStale = false;
            if (refresh)
            {
                pending = true;
                waiters ??= NewWaiter();
            }
        }

        ReplaceSubscription(identity, transitionGeneration);
        RaiseChanged();
        if (refresh) Schedule();
    }

    private Task OnSignal()
    {
        RequestRefresh();
        return Task.CompletedTask;
    }

    private void ReplaceSubscription(string? user, long expectedGeneration)
    {
        IDisposable? next = null;
        lock (sync)
        {
            if (!CanInstall(user, expectedGeneration)) return;
        }

        if (user is not null)
            next = realtime.Subscribe(user, OnSignal);

        bool accepted;
        IDisposable? previous = null;
        lock (sync)
        {
            accepted = CanInstall(user, expectedGeneration);
            if (accepted)
            {
                previous = subscription;
                subscription = next;
                next = null;
            }
        }

        next?.Dispose();
        previous?.Dispose();
    }

    // Called under sync; validation and installation share one serialized transition.
    private bool CanInstall(string? user, long expectedGeneration) =>
        !disposed && generation == expectedGeneration
        && string.Equals(userId, user, StringComparison.Ordinal);

    private void DisposeSubscription()
    {
        IDisposable? previous;
        lock (sync)
        {
            previous = subscription;
            subscription = null;
        }

        previous?.Dispose();
    }

    private bool Matches(long readGeneration)
    {
        lock (sync) return !disposed && readGeneration == generation;
    }

    private void RaiseChanged()
    {
        // One critical section covers the whole dispatch: disposal cannot start a new
        // callback and cannot interleave between handlers. Monitor reentrancy still lets
        // a handler dispose the state itself and stop the remaining handlers.
        lock (sync)
        {
            var handlers = Changed?.GetInvocationList();
            if (handlers is null) return;
            foreach (var handler in handlers)
            {
                if (disposed) return;
                try
                {
                    ((Action)handler)();
                }
                catch (Exception exception)
                {
                    Log(exception, "Notification change callback failed.");
                }
            }
        }
    }

    private void Log(Exception exception, string message) =>
        logger.LogWarning(exception, message);

    private static TaskCompletionSource NewWaiter() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);
}
