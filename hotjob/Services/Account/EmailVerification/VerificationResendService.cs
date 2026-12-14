using System.ComponentModel.DataAnnotations;
using System.Threading.Channels;
using hotjob.Services.Account.PasswordRecovery;

namespace hotjob.Services.Account.EmailVerification;

public sealed class VerificationResendQueue
{
    private readonly Channel<VerificationResendJob> queue = Channel.CreateBounded<VerificationResendJob>(
        new BoundedChannelOptions(100) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    public bool TryEnqueue(VerificationResendJob job) => queue.Writer.TryWrite(job);
    public bool TryRead(out VerificationResendJob? job) => queue.Reader.TryRead(out job);
    public IAsyncEnumerable<VerificationResendJob> ReadAllAsync(CancellationToken ct) => queue.Reader.ReadAllAsync(ct);
    public void Complete() => queue.Writer.TryComplete();
}

public sealed record VerificationResendJob(string Email, string BaseUrl);

public sealed class VerificationResendService(VerificationResendQueue queue, PasswordResetRateLimiter limiter,
    hotjob.Services.Email.PublicBaseUrlProvider publicBaseUrl,
    Microsoft.Extensions.Logging.ILogger<VerificationResendService>? logger = null)
{
    public const string Notice = "If an unconfirmed account matches that email, a verification link will be sent if delivery is available.";

    public string Request(string? email, string ip, string? requestOrigin = null)
    {
        var address = email?.Trim();
        if (address is { Length: > 0 and <= 254 } && new EmailAddressAttribute().IsValid(address) &&
            limiter.TryAcquire(address, ip) && publicBaseUrl.Resolve(requestOrigin) is { } origin
            && !queue.TryEnqueue(new(address, origin)))
        {
            logger?.LogWarning("Verification resend enqueue dropped: queue full.");
        }
        return Notice;
    }
}

public sealed class VerificationResendWorker(
    VerificationResendQueue queue, IServiceScopeFactory scopes,
    ILogger<VerificationResendWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var job in queue.ReadAllAsync(stoppingToken))
            {
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    var users = scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Identity.UserManager<hotjob.Models.Users.ApplicationUser>>();
                    var user = await users.FindByEmailAsync(job.Email);
                    if (user is not null && user.IsActive && !user.EmailConfirmed)
                        await scope.ServiceProvider.GetRequiredService<RegistrationVerificationDelivery>().SendAsync(user.Id, stoppingToken, job.BaseUrl);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (Exception exception)
                {
                    logger.LogWarning("Verification request failed ({FailureType}).", exception.GetType().Name);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    public override Task StopAsync(CancellationToken cancellationToken)
    {
        queue.Complete();
        return base.StopAsync(cancellationToken);
    }
}
