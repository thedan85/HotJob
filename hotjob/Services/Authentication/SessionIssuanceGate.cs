namespace hotjob.Services.Authentication;

// The application already uses process-local email-change challenges; this gate
// coordinates session issuance with confirmation in that same single instance.
internal static class SessionIssuanceGate
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public static async Task<T> RunAsync<T>(Func<Task<T>> action, CancellationToken cancellationToken)
    {
        await Gate.WaitAsync(cancellationToken);
        try { return await action(); }
        finally { Gate.Release(); }
    }
}
