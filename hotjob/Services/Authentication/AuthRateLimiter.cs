using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;

namespace hotjob.Services.Authentication;

/// <summary>
/// Rate limits for anonymous auth endpoints (login/register). Two layers:
/// a framework per-IP fixed window (<see cref="PolicyName"/>, higher cap
/// bounding password spraying) and a per-email fixed window enforced by
/// <see cref="UseAuthEmailPartition"/> from the normalized email buffered
/// from the JSON body (IP fallback). The per-email partition keeps one
/// account behind a shared proxy/NAT IP from blocking others, and one
/// account across many IPs in a single bucket. (EnableRateLimitingAttribute
/// carries one policy name, so the email layer lives in middleware.)
/// </summary>
public static class AuthRateLimiter
{
    public const string PolicyName = "auth";
    public const int IpPermitLimit = 100;
    public const int EmailPermitLimit = 10;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    internal const string EmailItemKey = "AuthRateEmail";

    // One fixed-window limiter per partition key (same retention as framework partitions).
    private sealed class EmailLimiterHolder
    {
        private readonly ConcurrentDictionary<string, FixedWindowRateLimiter> limiters = new(StringComparer.Ordinal);

        public RateLimitLease AttemptAcquire(string partitionKey) =>
            limiters.GetOrAdd(partitionKey, static _ => new FixedWindowRateLimiter(new FixedWindowRateLimiterOptions
            {
                PermitLimit = EmailPermitLimit,
                Window = Window,
                QueueLimit = 0
            })).AttemptAcquire(1);
    }

    public static IServiceCollection AddAuthRateLimiter(this IServiceCollection services)
    {
        services.AddSingleton<EmailLimiterHolder>();
        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.AddPolicy(PolicyName, httpContext =>
                RateLimitPartition.GetFixedWindowLimiter(
                    httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = IpPermitLimit,
                        Window = Window,
                        QueueLimit = 0
                    }));
        });
        return services;
    }

    /// <summary>Normalized-email partition key; IP fallback when no email was captured.</summary>
    public static string EmailPartitionKey(HttpContext httpContext) =>
        httpContext.Items.TryGetValue(EmailItemKey, out var value) && value is string email
            && !string.IsNullOrWhiteSpace(email)
            ? "email:" + email
            : "ip:" + (httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown");

    /// <summary>
    /// Buffers login/register JSON bodies before <c>UseRateLimiter</c>, captures
    /// the normalized email, and enforces the per-email window (429 when full).
    /// Rewinds the body for downstream model binding; unparseable bodies keep
    /// the IP fallback partition.
    /// </summary>
    public static IApplicationBuilder UseAuthEmailPartition(this IApplicationBuilder app) =>
        app.Use(async (httpContext, next) =>
        {
            if (!HttpMethods.IsPost(httpContext.Request.Method)
                || !(httpContext.Request.Path.StartsWithSegments("/api/auth/login")
                    || httpContext.Request.Path.StartsWithSegments("/api/account/register")))
            {
                await next().ConfigureAwait(false);
                return;
            }

            if (httpContext.Request.ContentLength is null or <= 8192)
                await CaptureEmailAsync(httpContext).ConfigureAwait(false);

            var holder = httpContext.RequestServices.GetService<EmailLimiterHolder>();
            if (holder is not null)
            {
                using var lease = holder.AttemptAcquire(EmailPartitionKey(httpContext));
                if (!lease.IsAcquired)
                {
                    httpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                    return;
                }
            }

            await next().ConfigureAwait(false);
        });

    private static async Task CaptureEmailAsync(HttpContext httpContext)
    {
        try
        {
            httpContext.Request.EnableBuffering();
            using var reader = new StreamReader(httpContext.Request.Body, Encoding.UTF8,
                detectEncodingFromByteOrderMarks: true, bufferSize: 4096, leaveOpen: true);
            var body = await reader.ReadToEndAsync(httpContext.RequestAborted).ConfigureAwait(false);
            httpContext.Request.Body.Position = 0;

            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return;
            foreach (var property in doc.RootElement.EnumerateObject())
            {
                if (!string.Equals(property.Name, "email", StringComparison.OrdinalIgnoreCase)
                    || property.Value.ValueKind != JsonValueKind.String)
                    continue;
                var email = property.Value.GetString()?.Trim().ToLowerInvariant();
                if (!string.IsNullOrEmpty(email) && email.Length <= 254)
                    httpContext.Items[EmailItemKey] = email;
                break;
            }
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or IOException)
        {
            // Fall back to the IP partition; downstream binding reports bad JSON.
            try { httpContext.Request.Body.Position = 0; } catch (InvalidOperationException) { }
        }
    }
}
