using System.Net;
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
    [Fact]
    public async Task AuthPolicy_Returns429AfterPerIpLimit()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddAuthRateLimiter();
        await using var app = builder.Build();
        app.UseRateLimiter();
        app.MapPost("/api/auth/login", () => Results.Ok())
            .WithMetadata(new EnableRateLimitingAttribute(AuthRateLimiter.PolicyName));
        await app.StartAsync();
        try
        {
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var client = new HttpClient();
            HttpStatusCode last = HttpStatusCode.OK;
            for (var i = 0; i <= AuthRateLimiter.PermitLimit; i++)
            {
                using var response = await client.PostAsync(address.TrimEnd('/') + "/api/auth/login", null);
                last = response.StatusCode;
                if (i < AuthRateLimiter.PermitLimit)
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
