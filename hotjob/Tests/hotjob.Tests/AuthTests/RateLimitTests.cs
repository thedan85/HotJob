using System.Net;
using System.Reflection;
using System.Text;
using hotjob.Services.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using hotjob.Tests.Support;

namespace hotjob.Tests;

public sealed class RateLimitTests
{
    private static async Task<(WebApplication App, string Address)> StartAppAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddAuthRateLimiter();
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            if (context.Request.Headers.TryGetValue("X-Test-Ip", out var ip)
                && IPAddress.TryParse(ip.ToString(), out var parsed))
                context.Connection.RemoteIpAddress = parsed;
            await next();
        });
        app.UseAuthEmailPartition();
        app.UseRateLimiter();
        app.MapPost("/api/auth/login", () => Results.Ok())
            .WithMetadata(new EnableRateLimitingAttribute(AuthRateLimiter.PolicyName));
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        return (app, address.TrimEnd('/'));
    }

    private static async Task<HttpStatusCode> PostLoginAsync(
        HttpClient client, string address, string email, string? ip = null)
    {
        var json = "{\"email\":\"" + email + "\",\"password\":\"x\"}";
        using var request = new HttpRequestMessage(HttpMethod.Post, address + "/api/auth/login")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        if (ip is not null)
            request.Headers.Add("X-Test-Ip", ip);
        using var response = await client.SendAsync(request);
        return response.StatusCode;
    }

    private static async Task<HttpStatusCode> PostRawAsync(
        HttpClient client, string address, string rawJson, string? ip = null, bool chunked = false)
    {
        HttpContent content = chunked
            ? new StreamContent(new NonSeekableStream(new MemoryStream(Encoding.UTF8.GetBytes(rawJson))))
            : new StringContent(rawJson, Encoding.UTF8, "application/json");
        using var request = new HttpRequestMessage(HttpMethod.Post, address + "/api/auth/login") { Content = content };
        if (ip is not null)
            request.Headers.Add("X-Test-Ip", ip);
        using var response = await client.SendAsync(request);
        return response.StatusCode;
    }

    private sealed class NonSeekableStream(MemoryStream inner) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken) =>
            inner.ReadAsync(buffer, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task TwoAccountsBehindOneIp_DoNotBlockEachOther()
    {
        var (app, address) = await StartAppAsync();
        await using var _ = app;
        try
        {
            using var client = new HttpClient();
            for (var i = 0; i < AuthRateLimiter.EmailPermitLimit; i++)
                Assert.Equal(HttpStatusCode.OK,
                    await PostLoginAsync(client, address, "alice@example.test", "203.0.113.1"));
            Assert.Equal(HttpStatusCode.TooManyRequests,
                await PostLoginAsync(client, address, "alice@example.test", "203.0.113.1"));
            Assert.Equal(HttpStatusCode.OK,
                await PostLoginAsync(client, address, "bob@example.test", "203.0.113.1"));
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Fact]
    public async Task OneAccountAcrossIps_SharesOneBucket()
    {
        var (app, address) = await StartAppAsync();
        await using var _ = app;
        try
        {
            using var client = new HttpClient();
            for (var i = 0; i < AuthRateLimiter.EmailPermitLimit; i++)
                Assert.Equal(HttpStatusCode.OK,
                    await PostLoginAsync(client, address, "carol@example.test", "203.0.113.1"));
            Assert.Equal(HttpStatusCode.TooManyRequests,
                await PostLoginAsync(client, address, "carol@example.test", "203.0.113.2"));
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Fact]
    public async Task OversizedBody_Returns413()
    {
        var (app, address) = await StartAppAsync();
        await using var _ = app;
        try
        {
            using var client = new HttpClient();
            var raw = "{\"email\":\"pad@example.test\",\"password\":\"x\",\"pad\":\"" + new string('x', 9000) + "\"}";
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge,
                await PostRawAsync(client, address, raw));
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Fact]
    public async Task DuplicateEmailKeys_ChargeLastValue()
    {
        var (app, address) = await StartAppAsync();
        await using var _ = app;
        try
        {
            using var client = new HttpClient();
            var raw = "{\"email\":\"junk@example.test\",\"email\":\"dupvictim@example.test\",\"password\":\"x\"}";
            for (var i = 0; i < AuthRateLimiter.EmailPermitLimit; i++)
                Assert.Equal(HttpStatusCode.OK, await PostRawAsync(client, address, raw));
            Assert.Equal(HttpStatusCode.TooManyRequests, await PostRawAsync(client, address, raw));
            // The junk first value was never charged.
            Assert.Equal(HttpStatusCode.OK,
                await PostLoginAsync(client, address, "junk@example.test"));
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Fact]
    public async Task ChunkedBody_ChargesSameEmailBucket()
    {
        var (app, address) = await StartAppAsync();
        await using var _ = app;
        try
        {
            using var client = new HttpClient();
            var raw = "{\"email\":\"chunked@example.test\",\"password\":\"x\"}";
            for (var i = 0; i < AuthRateLimiter.EmailPermitLimit; i++)
                Assert.Equal(HttpStatusCode.OK, await PostRawAsync(client, address, raw, chunked: true));
            Assert.Equal(HttpStatusCode.TooManyRequests,
                await PostLoginAsync(client, address, "chunked@example.test"));
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Fact]
    public async Task EmailHolder_EvictsIdlePartitions()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var holder = new AuthRateLimiter.EmailLimiterHolder(100, TimeSpan.FromMinutes(2), clock);
        using (var lease = holder.AttemptAcquire("email:a@example.test"))
            Assert.True(lease.IsAcquired);
        Assert.Equal(1, holder.Count);

        clock.Advance(TimeSpan.FromMinutes(3));
        using (var lease = holder.AttemptAcquire("email:b@example.test"))
            Assert.True(lease.IsAcquired);

        Assert.Equal(1, holder.Count);
    }

    [Fact]
    public void EmailHolder_CapsPartitionsIntoOverflowBucket()
    {
        var holder = new AuthRateLimiter.EmailLimiterHolder(2, TimeSpan.FromMinutes(1), TimeProvider.System);
        bool Acquire(string key)
        {
            using var lease = holder.AttemptAcquire(key);
            return lease.IsAcquired;
        }

        Assert.True(Acquire("email:k1@example.test"));
        Assert.True(Acquire("email:k2@example.test"));
        for (var i = 0; i < AuthRateLimiter.EmailPermitLimit; i++)
            Assert.True(Acquire("email:k3@example.test"));
        Assert.False(Acquire("email:k3@example.test"));
        // Beyond the cap, new keys share the exhausted overflow bucket.
        Assert.False(Acquire("email:k4@example.test"));
        Assert.True(holder.Count <= 3, $"holder grew to {holder.Count} partitions");
    }

    [Fact]
    public void EmailHolder_DisposedEntry_RetriesOnFreshEntry()
    {
        var holder = new AuthRateLimiter.EmailLimiterHolder(100, TimeSpan.FromMinutes(1), TimeProvider.System);
        using (var lease = holder.AttemptAcquire("email:race@example.test"))
            Assert.True(lease.IsAcquired);

        // Simulate the sweep disposing the entry a concurrent caller already
        // resolved: dispose its limiter while the entry stays mapped. Without
        // the retry, the next acquire throws ObjectDisposedException.
        var limitersField = typeof(AuthRateLimiter.EmailLimiterHolder)
            .GetField("limiters", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var limiters = (System.Collections.IDictionary)limitersField.GetValue(holder)!;
        var entry = limiters["email:race@example.test"]!;
        ((IDisposable)entry.GetType().GetProperty("Limiter")!.GetValue(entry)!).Dispose();

        using var lease2 = holder.AttemptAcquire("email:race@example.test");
        Assert.True(lease2.IsAcquired);
        Assert.Equal(1, holder.Count);
    }

    [Fact]
    public async Task ForwardedHeaders_OptInTrustsOnlyConfiguredProxy()
    {
        Assert.Equal("198.51.100.7", await ForwardedForAsync(enabled: true));
        Assert.Equal("127.0.0.1", await ForwardedForAsync(enabled: false));
    }

    private static async Task<string> ForwardedForAsync(bool enabled)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ForwardedHeaders:Enabled"] = enabled ? "true" : "false",
            ["ForwardedHeaders:KnownProxies:0"] = "127.0.0.1"
        }).Build();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        app.UseAuthForwardedHeaders(config);
        app.MapPost("/api/auth/login", (HttpContext context) =>
            Results.Text(context.Connection.RemoteIpAddress?.ToString() ?? "none"));
        await app.StartAsync();
        try
        {
            var address = app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!.Addresses.Single().TrimEnd('/');
            using var client = new HttpClient();
            using var request = new HttpRequestMessage(HttpMethod.Post, address + "/api/auth/login")
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json")
            };
            request.Headers.Add("X-Forwarded-For", "198.51.100.7");
            using var response = await client.SendAsync(request);
            return await response.Content.ReadAsStringAsync();
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task IpPolicy_BoundsSprayingAcrossManyAccounts()
    {
        var (app, address) = await StartAppAsync();
        await using var _ = app;
        try
        {
            using var client = new HttpClient();
            HttpStatusCode last = HttpStatusCode.OK;
            for (var i = 0; i <= AuthRateLimiter.IpPermitLimit; i++)
            {
                last = await PostLoginAsync(client, address, "spray" + i + "@example.test", "203.0.113.9");
                if (i < AuthRateLimiter.IpPermitLimit)
                    Assert.Equal(HttpStatusCode.OK, last);
            }
            Assert.Equal(HttpStatusCode.TooManyRequests, last);
        }
        finally
        {
            await app.StopAsync();
        }
    }
}
