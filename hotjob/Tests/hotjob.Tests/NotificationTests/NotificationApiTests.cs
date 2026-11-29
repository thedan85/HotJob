using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Xml.Linq;
using hotjob.Controllers;
using hotjob.Data;
using hotjob.Models;
using hotjob.Models.Application;
using hotjob.Models.Job;
using hotjob.Models.Resume;
using hotjob.Models.Users;
using hotjob.Repositories.Employer;
using hotjob.Services.Common;
using hotjob.Services.Employer;
using hotjob.Services.Notifications;
using hotjob.Tests.Support;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace hotjob.Tests.NotificationTests;

/// <summary>
/// Route-level contract for the shared personal inbox: every authenticated active
/// account may read and mark its own messages, and JobAlert rows stay out.
/// </summary>
public sealed class NotificationApiTests
{
    private static readonly (string Method, string Path)[] Routes =
    [
        ("GET", "/api/notifications"),
        ("GET", "/api/notifications/unread-count"),
        ("PUT", "/api/notifications/{id}/read"),
        ("PUT", "/api/notifications/read-all")
    ];

    [Fact]
    public async Task PersonalRoutes_RequireBearerButNotCandidateRole()
    {
        await using var fx = await TestFixture.CreateAsync(
            sqliteConnectionString: NamedConnection());
        var employer = await fx.SeedUserAsync("employer@example.com", role: AppRoles.Employer);
        var note = new Notification { UserId = employer.Id, Title = "Employer message" };
        fx.Db.Notifications.Add(note);
        await fx.Db.SaveChangesAsync();
        await using var app = await CreateAppAsync(fx);

        using (var anonymous = CreateClient(app))
        {
            foreach (var (method, path) in Routes)
            {
                using var response = await SendAsync(anonymous, method, Route(path, note.Id));
                Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            }
        }

        using var employerClient = CreateClient(app, employer.Id, AppRoles.Employer);
        foreach (var (method, path) in Routes)
        {
            using var response = await SendAsync(employerClient, method, Route(path, note.Id));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var body = await ReadBodyAsync(response);
            Assert.True(body.RootElement.GetProperty("success").GetBoolean());
        }
    }

    [Fact]
    public async Task PersonalRoutes_ReturnOwnedEnvelopes()
    {
        await using var fx = await TestFixture.CreateAsync(
            sqliteConnectionString: NamedConnection());
        var owner = await fx.SeedUserAsync("owner@example.com", role: AppRoles.Candidate);
        var other = await fx.SeedUserAsync("other@example.com", role: AppRoles.Candidate);
        var createdAt = new DateTime(2026, 11, 28, 9, 30, 0, DateTimeKind.Utc);
        var newer = new Notification
        {
            UserId = owner.Id,
            Title = "Own newer",
            Content = "Body",
            CreatedAt = createdAt
        };
        var older = new Notification
        {
            UserId = owner.Id,
            Title = "Own older",
            CreatedAt = createdAt.AddHours(-1)
        };
        var foreign = new Notification { UserId = other.Id, Title = "Foreign" };
        var alert = new Notification
        {
            UserId = owner.Id,
            Title = "Alert",
            Kind = NotificationKinds.JobAlert
        };
        fx.Db.Notifications.AddRange(newer, older, foreign, alert);
        await fx.Db.SaveChangesAsync();
        await using var app = await CreateAppAsync(fx);
        using var client = CreateClient(app, owner.Id, AppRoles.Candidate);

        using (var response = await client.GetAsync("/api/notifications"))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var body = await ReadBodyAsync(response);
            Assert.True(body.RootElement.GetProperty("success").GetBoolean());
            var data = body.RootElement.GetProperty("data");
            Assert.Equal(2, data.GetProperty("totalCount").GetInt32());
            var items = data.GetProperty("items");
            Assert.Equal(2, items.GetArrayLength());
            var first = items[0];
            Assert.Equal(newer.Id, first.GetProperty("id").GetInt32());
            Assert.Equal("Own newer", first.GetProperty("title").GetString());
            Assert.Equal("Body", first.GetProperty("content").GetString());
            Assert.False(first.GetProperty("isRead").GetBoolean());
            Assert.Equal(createdAt, first.GetProperty("createdAt").GetDateTime());
            Assert.Equal(JsonValueKind.Null, first.GetProperty("kind").ValueKind);
            Assert.Equal(older.Id, items[1].GetProperty("id").GetInt32());
            Assert.DoesNotContain(foreign.Id,
                items.EnumerateArray().Select(item => item.GetProperty("id").GetInt32()));
            Assert.DoesNotContain(alert.Id,
                items.EnumerateArray().Select(item => item.GetProperty("id").GetInt32()));
        }

        using (var response = await client.GetAsync("/api/notifications/unread-count"))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var body = await ReadBodyAsync(response);
            Assert.True(body.RootElement.GetProperty("success").GetBoolean());
            Assert.Equal(2, body.RootElement.GetProperty("data").GetInt32());
        }

        using (var response = await client.PutAsync($"/api/notifications/{newer.Id}/read", null))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var body = await ReadBodyAsync(response);
            Assert.True(body.RootElement.GetProperty("success").GetBoolean());
            var data = body.RootElement.GetProperty("data");
            Assert.Equal(newer.Id, data.GetProperty("id").GetInt32());
            Assert.True(data.GetProperty("isRead").GetBoolean());
        }

        foreach (var hiddenId in new[] { foreign.Id, alert.Id })
        {
            using var response = await client.PutAsync($"/api/notifications/{hiddenId}/read", null);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            using var body = await ReadBodyAsync(response);
            Assert.False(body.RootElement.GetProperty("success").GetBoolean());
        }

        using (var response = await client.PutAsync("/api/notifications/read-all", null))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var body = await ReadBodyAsync(response);
            Assert.True(body.RootElement.GetProperty("success").GetBoolean());
            Assert.Equal(1, body.RootElement.GetProperty("data").GetInt32());
        }

        using (var response = await client.GetAsync("/api/notifications/unread-count"))
        {
            using var body = await ReadBodyAsync(response);
            Assert.Equal(0, body.RootElement.GetProperty("data").GetInt32());
        }

        Assert.False((await fx.Db.Notifications.AsNoTracking()
            .SingleAsync(row => row.Id == foreign.Id)).IsRead);
        Assert.False((await fx.Db.Notifications.AsNoTracking()
            .SingleAsync(row => row.Id == alert.Id)).IsRead);
    }

    [Fact]
    public void NotifyXmlDocumentation_ContainsRetryWarning()
    {
        var xmlPath = Path.Combine(AppContext.BaseDirectory, "hotjob.xml");
        Assert.True(File.Exists(xmlPath), $"Generated XML documentation is missing at {xmlPath}.");

        var notifyMember = Assert.Single(XDocument.Load(xmlPath).Descendants("member")
            .Where(member => (member.Attribute("name")?.Value ?? string.Empty)
                .Contains("EmployerApplicationsController.Notify(", StringComparison.Ordinal)));

        Assert.Contains(
            "This endpoint is not retry-idempotent: automatic retries can duplicate the message.",
            notifyMember.Value,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task ManualMessage_PaddedLimitsAgreeAcrossRouteAndService()
    {
        await using var fx = await TestFixture.CreateAsync(sqliteConnectionString: NamedConnection());
        var employer = await fx.SeedUserAsync("hr-route@example.com", role: AppRoles.Employer);
        var company = new CompanyProfile { CompanyName = "Route Co", Status = CompanyStatus.Approved };
        fx.Db.CompanyProfiles.Add(company);
        await fx.Db.SaveChangesAsync();
        fx.Db.Employers.Add(new Employer
        {
            UserId = employer.Id,
            CompanyProfileId = company.Id,
            FullName = "HR",
            MembershipStatus = MembershipStatus.Active
        });
        var candidate = await fx.SeedUserAsync("candidate-route@example.com", role: AppRoles.Candidate);
        var profile = new Candidate { UserId = candidate.Id, FullName = "Route Candidate" };
        fx.Db.Candidates.Add(profile);
        await fx.Db.SaveChangesAsync();
        var resume = new Resume { CandidateId = profile.Id, Title = "CV", IsPrimary = true };
        fx.Db.Resumes.Add(resume);
        await fx.Db.SaveChangesAsync();
        var job = new JobPosting
        {
            CompanyProfileId = company.Id,
            Title = "Route Job",
            Description = "Build APIs.",
            Status = JobStatus.Published
        };
        fx.Db.JobPostings.Add(job);
        await fx.Db.SaveChangesAsync();
        var application = new Application
        {
            JobPostingId = job.Id,
            ResumeId = resume.Id,
            CandidateId = profile.Id,
            CurrentStatus = ApplicationStatus.Pending
        };
        fx.Db.Applications.Add(application);
        await fx.Db.SaveChangesAsync();

        await using var app = await CreateAppAsync(fx);
        using var client = CreateClient(app, employer.Id, AppRoles.Employer);
        var paddedTitle = " " + new string('a', 200) + " ";
        var paddedContent = " " + new string('b', 2000) + " ";

        using (var response = await PostNotifyAsync(client, application.Id, paddedTitle, paddedContent))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var body = await ReadBodyAsync(response);
            Assert.True(body.RootElement.GetProperty("success").GetBoolean());
        }
        var routed = await fx.Db.Notifications.AsNoTracking().SingleAsync();
        Assert.Equal(new string('a', 200), routed.Title);
        Assert.Equal(new string('b', 2000), routed.Content);
        Assert.Equal(NotificationKinds.EmployerMessage, routed.Kind);

        var service = app.Services.GetRequiredService<INotificationService>();
        var direct = await service.NotifyAsync(employer.Id, application.Id,
            new hotjob.DTOs.Employer.SendNotificationRequest
            {
                Title = paddedTitle,
                Content = paddedContent
            });
        Assert.True(direct.Success, string.Join("; ", direct.Errors));
        var notes = await fx.Db.Notifications.AsNoTracking().OrderBy(note => note.Id).ToListAsync();
        Assert.Equal(2, notes.Count);
        Assert.Equal(new string('a', 200), notes[1].Title);
        Assert.Equal(new string('b', 2000), notes[1].Content);

        using (var response = await PostNotifyAsync(client, application.Id, new string('a', 201), null))
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var directTitle = await service.NotifyAsync(employer.Id, application.Id,
            new hotjob.DTOs.Employer.SendNotificationRequest { Title = new string('a', 201) });
        Assert.False(directTitle.Success);
        Assert.Equal(ServiceErrorType.Validation, directTitle.ErrorType);

        using (var response = await PostNotifyAsync(client, application.Id, "OK", new string('c', 2001)))
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var directContent = await service.NotifyAsync(employer.Id, application.Id,
            new hotjob.DTOs.Employer.SendNotificationRequest
            {
                Title = "OK",
                Content = new string('c', 2001)
            });
        Assert.False(directContent.Success);
        Assert.Equal(ServiceErrorType.Validation, directContent.ErrorType);
        Assert.Equal(2, await fx.Db.Notifications.CountAsync());
    }

    private static Task<HttpResponseMessage> PostNotifyAsync(
        HttpClient client, int applicationId, string title, string? content)
    {
        var json = JsonSerializer.Serialize(new { title, content });
        return client.PostAsync($"/api/employer/applications/{applicationId}/notify",
            new StringContent(json, Encoding.UTF8, "application/json"));
    }

    private static string NamedConnection() =>
        $"Data Source=notification-api-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";

    private static string Route(string path, int id) => path.Replace("{id}", id.ToString());

    private static async Task<WebApplication> CreateAppAsync(TestFixture fx)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddControllers()
            .AddApplicationPart(typeof(ApiControllerBase).Assembly);
        builder.Services.AddAuthentication("Bearer")
            .AddScheme<AuthenticationSchemeOptions, TestAuthenticationHandler>("Bearer", _ => { });
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton<INotificationInboxService>(
            new NotificationInboxService(
                fx.Services.GetRequiredService<IServiceScopeFactory>(),
                new RecordingBroadcaster()));
        var repo = new ApplicantRepository(fx.Db);
        builder.Services.AddSingleton<IApplicantRepository>(repo);
        builder.Services.AddSingleton<IApplicantService>(
            new ApplicantService(repo, NullLogger<ApplicantService>.Instance, TimeProvider.System));
        builder.Services.AddSingleton<IInterviewService>(
            new InterviewService(repo, TimeProvider.System, NullLogger<InterviewService>.Instance));
        builder.Services.AddSingleton<INotificationService>(new NotificationService(repo, TimeProvider.System));

        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapControllers();
        await app.StartAsync();
        return app;
    }

    private static HttpClient CreateClient(WebApplication app, string? userId = null, string? roles = null)
    {
        var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        if (userId is null)
            return client;

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "test");
        client.DefaultRequestHeaders.Add("X-Test-User-Id", userId);
        if (roles is not null)
            client.DefaultRequestHeaders.Add("X-Test-Roles", roles);
        return client;
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, string method, string path)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        return await client.SendAsync(request);
    }

    private static async Task<JsonDocument> ReadBodyAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync());

    private sealed class TestAuthenticationHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var userId = Request.Headers["X-Test-User-Id"].FirstOrDefault();
            var authorization = Request.Headers["Authorization"].FirstOrDefault();
            if (string.IsNullOrWhiteSpace(userId)
                || authorization is null
                || !authorization.StartsWith("Bearer ", StringComparison.Ordinal))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, userId) };
            var roles = Request.Headers["X-Test-Roles"].FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(roles))
            {
                claims.AddRange(roles.Split(',', StringSplitOptions.RemoveEmptyEntries)
                    .Select(role => new Claim(ClaimTypes.Role, role.Trim())));
            }

            var identity = new ClaimsIdentity(claims, Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(
                new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
        }
    }
}
