using Microsoft.AspNetCore.Components.Server.Circuits;

namespace hotjob.Services.Notifications;

/// <summary>
/// Maps SignalR circuit lifecycle to the scoped notification state. The account-status
/// handler stays registered independently.
/// </summary>
public sealed class NotificationCircuitHandler(NotificationCircuitState state) : CircuitHandler
{
    public override Task OnConnectionUpAsync(Circuit circuit, CancellationToken cancellationToken)
    {
        state.SetConnected(true);
        return Task.CompletedTask;
    }

    public override Task OnConnectionDownAsync(Circuit circuit, CancellationToken cancellationToken)
    {
        state.SetConnected(false);
        return Task.CompletedTask;
    }

    public override Task OnCircuitClosedAsync(Circuit circuit, CancellationToken cancellationToken)
    {
        state.SetConnected(false);
        return state.DisposeAsync().AsTask();
    }
}
