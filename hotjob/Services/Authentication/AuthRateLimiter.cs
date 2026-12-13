using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Configuration;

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

    internal const int MaxBodyBytes = 8192;

    // Bounded per-key limiters: idle entries are swept+disposed after one idle
    // window, and beyond the partition cap new keys share a single overflow
    // bucket, so distinct attacker-controlled emails cannot grow memory.
    internal sealed class EmailLimiterHolder
    {
        internal const int DefaultMaxPartitions = 10_000;
        private const string OverflowKey = "overflow:partitions";

        private sealed class Entry(FixedWindowRateLimiter limiter, long lastUsedTicks)
        {
            public FixedWindowRateLimiter Limiter { get; } = limiter;
            public long LastUsedTicks = lastUsedTicks;
        }

        private readonly ConcurrentDictionary<string, Entry> limiters = new(StringComparer.Ordinal);
        private readonly int maxPartitions;
        private readonly TimeSpan window;
        private readonly long idleTicks;
        private readonly TimeProvider timeProvider;
        private readonly object sweepGate = new();
        private long nextSweepTicks;

        internal EmailLimiterHolder()
            : this(DefaultMaxPartitions, Window, TimeProvider.System)
        {
        }

        internal EmailLimiterHolder(int maxPartitions, TimeSpan window, TimeProvider timeProvider)
        {
            this.maxPartitions = maxPartitions;
            this.window = window;
            idleTicks = window.Ticks;
            this.timeProvider = timeProvider;
        }

        internal int Count => limiters.Count;

        public RateLimitLease AttemptAcquire(string partitionKey)
        {
            var nowTicks = timeProvider.GetUtcNow().Ticks;
            SweepIfDue(nowTicks);

            for (var attempt = 0; ; attempt++)
            {
                Entry entry;
                string resolvedKey;
                if (limiters.TryGetValue(partitionKey, out var existing))
                {
                    entry = existing;
                    resolvedKey = partitionKey;
                }
                else
                {
                    resolvedKey = limiters.Count >= maxPartitions ? OverflowKey : partitionKey;
                    entry = limiters.GetOrAdd(resolvedKey, _ => new Entry(new FixedWindowRateLimiter(
                        new FixedWindowRateLimiterOptions
                        {
                            PermitLimit = EmailPermitLimit,
                            Window = window,
                            QueueLimit = 0
                        }), nowTicks));
                }

                Volatile.Write(ref entry.LastUsedTicks, nowTicks);
                try
                {
                    return entry.Limiter.AttemptAcquire(1);
                }
                catch (ObjectDisposedException) when (attempt == 0)
                {
                    // The sweep disposed this entry after it was resolved.
                    // Evict it if still mapped, then retry on a fresh entry.
                    if (limiters.TryRemove(resolvedKey, out var removed)
                        && !ReferenceEquals(removed, entry))
                        limiters.TryAdd(resolvedKey, removed);
                }
            }
        }

        private void SweepIfDue(long nowTicks)
        {
            if (nowTicks < Interlocked.Read(ref nextSweepTicks))
                return;
            lock (sweepGate)
            {
                if (nowTicks < nextSweepTicks)
                    return;
                nextSweepTicks = nowTicks + idleTicks;
                foreach (var pair in limiters)
                {
                    if (nowTicks - Interlocked.Read(ref pair.Value.LastUsedTicks) > idleTicks
                        && limiters.TryRemove(pair.Key, out var evicted))
                    {
                        evicted.Limiter.Dispose();
                    }
                }
            }
        }
    }

    public static IServiceCollection AddAuthRateLimiter(this IServiceCollection services)
    {
        services.AddSingleton(_ => new EmailLimiterHolder());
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

            if (await CaptureEmailAsync(httpContext).ConfigureAwait(false))
            {
                httpContext.Response.StatusCode = StatusCodes.Status413RequestEntityTooLarge;
                return;
            }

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

    // Returns true when the body exceeds MaxBodyBytes (caller answers 413).
    // Reads at most MaxBodyBytes+1 bytes regardless of declared/chunked length,
    // so capture is never unbounded. Keeps the LAST string email property,
    // matching System.Text.Json model-binder duplicate-key semantics.
    private static async Task<bool> CaptureEmailAsync(HttpContext httpContext)
    {
        var counted = new MemoryStream();
        try
        {
            httpContext.Request.EnableBuffering();
            var chunk = new byte[4096];
            var total = 0;
            while (true)
            {
                var read = await httpContext.Request.Body
                    .ReadAsync(chunk.AsMemory(), httpContext.RequestAborted).ConfigureAwait(false);
                if (read == 0)
                    break;
                total += read;
                if (total > MaxBodyBytes)
                    return true;
                counted.Write(chunk, 0, read);
            }

            httpContext.Request.Body.Position = 0;
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException)
        {
            // Fall back to the IP partition; downstream binding reports the error.
            try { httpContext.Request.Body.Position = 0; } catch (InvalidOperationException) { }
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(counted.ToArray()).TrimStart('\uFEFF'));
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return false;
            foreach (var property in doc.RootElement.EnumerateObject())
            {
                if (!string.Equals(property.Name, "email", StringComparison.OrdinalIgnoreCase)
                    || property.Value.ValueKind != JsonValueKind.String)
                    continue;
                var email = property.Value.GetString()?.Trim().ToLowerInvariant();
                if (!string.IsNullOrEmpty(email) && email.Length <= 254)
                    httpContext.Items[EmailItemKey] = email;
            }
        }
        catch (JsonException)
        {
            // IP fallback partition applies.
        }

        return false;
    }

    /// <summary>
    /// Opt-in trusted-proxy handling. Default (ForwardedHeaders:Enabled=false)
    /// trusts nothing: RemoteIpAddress is the direct peer. Enable only when a
    /// known proxy strips/spoofs client headers, listing every hop in
    /// ForwardedHeaders:KnownProxies / KnownNetworks. Never trust-all.
    /// </summary>
    public static IApplicationBuilder UseAuthForwardedHeaders(
        this IApplicationBuilder app, IConfiguration configuration)
    {
        if (!configuration.GetValue("ForwardedHeaders:Enabled", false))
            return app;

        var options = new ForwardedHeadersOptions
        {
            ForwardedHeaders = ForwardedHeaders.XForwardedFor,
            ForwardLimit = 1
        };
        foreach (var proxy in configuration.GetSection("ForwardedHeaders:KnownProxies").Get<string[]>() ?? [])
            options.KnownProxies.Add(IPAddress.Parse(proxy));
        foreach (var network in configuration.GetSection("ForwardedHeaders:KnownNetworks").Get<string[]>() ?? [])
            options.KnownIPNetworks.Add(System.Net.IPNetwork.Parse(network));

        return app.UseForwardedHeaders(options);
    }
}
