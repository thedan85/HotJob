using System.Net;
using System.Text;
using hotjob.Services.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Hosting;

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
