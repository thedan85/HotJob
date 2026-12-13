using hotjob.Data;
using hotjob.Models.Billing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace hotjob.Services.Billing;

/// <summary>
/// Flips abandoned pending payments older than the payment window to
/// <see cref="PaymentStatus.Expired"/>. Mirrors JobExpiryService; a separate scope keeps
/// its DbContext off the Blazor circuits. A late verified success can still revive one.
/// </summary>
public sealed class PaymentExpiryService(
    IServiceScopeFactory scopeFactory,
    TimeProvider timeProvider,
    IOptions<BillingOptions> billingOptions,
    ILogger<PaymentExpiryService> logger) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopeFactory.CreateScope();
                var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                var cutoff = timeProvider.GetUtcNow().UtcDateTime
                    .AddMinutes(-billingOptions.Value.PaymentWindowMinutes);
                var expired = await ExpireAsync(dbContext, cutoff, stoppingToken);
                if (expired > 0)
                {
                    logger.LogInformation("Expired {Count} pending payments.", expired);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Payment expiry sweep failed.");
            }

            try
            {
                await Task.Delay(Interval, timeProvider, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>Marks pending payments created at or before <paramref name="cutoff"/> as expired.</summary>
    public static Task<int> ExpireAsync(
        ApplicationDbContext dbContext,
        DateTime cutoff,
        CancellationToken cancellationToken = default) =>
        dbContext.Payments
            .Where(payment => payment.Status == PaymentStatus.Pending && payment.CreatedAt <= cutoff)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(payment => payment.Status, PaymentStatus.Expired),
                cancellationToken);
}
