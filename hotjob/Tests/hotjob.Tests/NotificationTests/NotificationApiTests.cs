using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Xml.Linq;
using hotjob.Controllers;
using hotjob.Data;
using hotjob.DTOs.Notifications;
using hotjob.Models;
using hotjob.Models.Admin;
using hotjob.Models.Application;
using hotjob.Models.Job;
using hotjob.Models.Resume;
using hotjob.Models.Users;
using hotjob.Repositories.Employer;
using hotjob.Services.Admin;
using hotjob.Services.Common;
using hotjob.Services.Employer;
using hotjob.Services.Notifications;
using hotjob.Tests.Support;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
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
        Assert.Null(routed.Kind);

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

    [Fact]
    public async Task BroadcastRoute_RequiresAdminAndReturnsRawResult()
    {
        await using var fx = await TestFixture.CreateAsync(sqliteConnectionString: NamedConnection());
        var admin = await fx.SeedUserAsync(
            $"broadcast-admin-{Guid.NewGuid():N}@example.com", role: AppRoles.Admin);
        var candidate = await fx.SeedUserAsync(
            $"broadcast-candidate-{Guid.NewGuid():N}@example.com", role: AppRoles.Candidate);
        await using var app = await CreateAppAsync(fx);

        using (var anonymous = CreateClient(app))
        using (var response = await PostBroadcastAsync(
                   anonymous, BroadcastBody(Guid.NewGuid())))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        using (var nonAdmin = CreateClient(app, candidate.Id, AppRoles.Candidate, candidate.Email))
        using (var response = await PostBroadcastAsync(
                   nonAdmin, BroadcastBody(Guid.NewGuid())))
        {
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        }

        using var adminClient = CreateClient(app, admin.Id, AppRoles.Admin, admin.Email);
        using var ok = await PostBroadcastAsync(adminClient, BroadcastBody(Guid.NewGuid()));
        await AssertBroadcastResultAsync(ok);
    }

    [Fact]
    public async Task DerivedRoute_DoesNotExposeInheritedAlias()
    {
        await using var fx = await TestFixture.CreateAsync(sqliteConnectionString: NamedConnection());
        var admin = await fx.SeedUserAsync(
            $"route-admin-{Guid.NewGuid():N}@example.com", role: AppRoles.Admin);
        // "All" targets candidate/employer inboxes only; seed one real recipient.
        await fx.SeedUserAsync(
            $"route-candidate-{Guid.NewGuid():N}@example.com", role: AppRoles.Candidate);
        await using var app = await CreateAppAsync(fx);
        using var client = CreateClient(app, admin.Id, AppRoles.Admin, admin.Email);

        using (var alias = await client.PostAsync(
                   "/api/admin/AdminNotifications/broadcasts",
                   JsonContent.Create(BroadcastBody(Guid.NewGuid()))))
        {
            Assert.Equal(HttpStatusCode.NotFound, alias.StatusCode);
        }

        using var routed = await PostBroadcastAsync(client, BroadcastBody(Guid.NewGuid()));
        await AssertBroadcastResultAsync(routed);
    }

    [Fact]
    public async Task BroadcastRoute_UsesServerActorAndReplayContract()
    {
        await using var fx = await TestFixture.CreateAsync(sqliteConnectionString: NamedConnection());
        var admin = await fx.SeedUserAsync(
            $"actor-admin-{Guid.NewGuid():N}@example.com", role: AppRoles.Admin);
        var forged = await fx.SeedUserAsync(
            $"forged-admin-{Guid.NewGuid():N}@example.com", role: AppRoles.Admin);
        var candidate = await fx.SeedUserAsync(
            $"target-candidate-{Guid.NewGuid():N}@example.com", role: AppRoles.Candidate);
        await using var app = await CreateAppAsync(fx);
        using var client = CreateClient(app, admin.Id, AppRoles.Admin, admin.Email);
        var requestId = Guid.NewGuid();

        var forgedBody = new
        {
            requestId,
            audience = "Candidate",
            title = "Server actor",
            content = "Hello",
            adminUserId = forged.Id,
            actorId = forged.Id,
            adminEmail = forged.Email,
            recipientUserIds = new[] { forged.Id }
        };
        string original;
        using (var first = await PostBroadcastAsync(client, forgedBody))
        {
            await AssertBroadcastResultAsync(first);
            original = await first.Content.ReadAsStringAsync();
        }

        using (var replay = await PostBroadcastAsync(client, forgedBody))
        {
            await AssertSameBroadcastResultAsync(replay, original);
        }

        using (var changed = await PostBroadcastAsync(client, new
               {
                   requestId,
                   audience = "All",
                   title = "Server actor",
                   content = "Hello"
               }))
        {
            var text = await changed.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.Conflict, changed.StatusCode);
            using var body = JsonDocument.Parse(text);
            Assert.Equal(JsonValueKind.Array, body.RootElement.ValueKind);
            Assert.Contains("different broadcast", text, StringComparison.OrdinalIgnoreCase);
        }

        var submission = Assert.Single(await fx.Db.NotificationBroadcasts.AsNoTracking().ToListAsync());
        Assert.Equal(admin.Id, submission.AdminUserId);
        Assert.Equal("Candidate", submission.Audience);
        Assert.Equal(1, submission.RecipientCount);
        var notifications = await fx.Db.Notifications.AsNoTracking().ToListAsync();
        Assert.Single(notifications);
        Assert.Equal(candidate.Id, notifications[0].UserId);
        var audit = Assert.Single(await fx.Db.AdminAuditLogs.AsNoTracking().ToListAsync());
        Assert.Equal(admin.Id, audit.AdminUserId);
        Assert.Equal(admin.Email, audit.AdminEmail);
        Assert.Equal(AuditActions.NotificationBroadcast, audit.Action);
    }

    [Theory]
    [InlineData("empty-key")]
    [InlineData("missing-audience")]
    [InlineData("bad-audience")]
    [InlineData("missing-title")]
    [InlineData("long-title")]
    [InlineData("missing-content")]
    [InlineData("long-content")]
    public async Task BroadcastRoute_ValidatesBody(string scenario)
    {
        await using var fx = await TestFixture.CreateAsync(sqliteConnectionString: NamedConnection());
        var admin = await fx.SeedUserAsync(
            $"validation-admin-{Guid.NewGuid():N}@example.com", role: AppRoles.Admin);
        await using var app = await CreateAppAsync(fx);
        using var client = CreateClient(app, admin.Id, AppRoles.Admin, admin.Email);
        var body = new Dictionary<string, object?>
        {
            ["requestId"] = scenario == "empty-key" ? Guid.Empty : Guid.NewGuid(),
            ["audience"] = scenario switch
            {
                "missing-audience" => null,
                "bad-audience" => "Everyone",
                _ => "All"
            },
            ["title"] = scenario switch
            {
                "missing-title" => null,
                "long-title" => new string('a', 201),
                _ => "Title"
            },
            ["content"] = scenario switch
            {
                "missing-content" => null,
                "long-content" => new string('c', 2001),
                _ => "Content"
            }
        };

        using var response = await PostBroadcastAsync(client, body);
        await AssertErrorArrayAsync(response, HttpStatusCode.BadRequest);
        Assert.Empty(await fx.Db.NotificationBroadcasts.AsNoTracking().ToListAsync());
        Assert.Empty(await fx.Db.Notifications.AsNoTracking().ToListAsync());
        Assert.Empty(await fx.Db.AdminAuditLogs.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task BroadcastRoute_PaddedLimitsAgreeWithDirectService()
    {
        await using var fx = await TestFixture.CreateAsync(sqliteConnectionString: NamedConnection());
        var admin = await fx.SeedUserAsync(
            $"padded-admin-{Guid.NewGuid():N}@example.com", role: AppRoles.Admin);
        await fx.SeedUserAsync(
            $"padded-candidate-{Guid.NewGuid():N}@example.com", role: AppRoles.Candidate);
        await using var app = await CreateAppAsync(fx);
        using var client = CreateClient(app, admin.Id, AppRoles.Admin, admin.Email);
        var paddedTitle = " " + new string('a', 200) + " ";
        var paddedContent = " " + new string('b', 2000) + " ";
        var requestId = Guid.NewGuid();

        string routedResult;
        using (var response = await PostBroadcastAsync(
                   client, BroadcastBody(requestId, title: paddedTitle, content: paddedContent)))
        {
            await AssertBroadcastResultAsync(response);
            routedResult = await response.Content.ReadAsStringAsync();
        }

        var routed = Assert.Single(await fx.Db.NotificationBroadcasts.AsNoTracking().ToListAsync());
        Assert.Equal(new string('a', 200), routed.Title);
        Assert.Equal(new string('b', 2000), routed.Content);

        // Direct service path uses the same named database and the fixture's own actor identity.
        fx.SignInAdmin(admin.Id, admin.Email!);
        var service = BroadcastTestSupport.Service(fx, new RecordingBroadcaster());
        var direct = await service.SendAsync(new CreateBroadcastRequest
        {
            RequestId = Guid.NewGuid(),
            Audience = "All",
            Title = paddedTitle,
            Content = paddedContent
        });
        Assert.True(direct.Success, string.Join("; ", direct.Errors));
        var submissions = await fx.Db.NotificationBroadcasts.AsNoTracking()
            .OrderBy(row => row.Id).ToListAsync();
        Assert.Equal(2, submissions.Count);
        Assert.All(submissions, row =>
        {
            Assert.Equal(new string('a', 200), row.Title);
            Assert.Equal(new string('b', 2000), row.Content);
        });

        using (var response = await PostBroadcastAsync(
                   client, BroadcastBody(Guid.NewGuid(), title: new string('a', 201))))
        {
            await AssertErrorArrayAsync(response, HttpStatusCode.BadRequest);
        }
        var longTitle = await service.SendAsync(new CreateBroadcastRequest
        {
            RequestId = Guid.NewGuid(),
            Audience = "All",
            Title = new string('a', 201),
            Content = "Content"
        });
        Assert.Equal(ServiceErrorType.Validation, longTitle.ErrorType);

        using (var response = await PostBroadcastAsync(
                   client, BroadcastBody(Guid.NewGuid(), content: new string('c', 2001))))
        {
            await AssertErrorArrayAsync(response, HttpStatusCode.BadRequest);
        }
        var longContent = await service.SendAsync(new CreateBroadcastRequest
        {
            RequestId = Guid.NewGuid(),
            Audience = "All",
            Title = "Title",
            Content = new string('c', 2001)
        });
        Assert.Equal(ServiceErrorType.Validation, longContent.ErrorType);
        Assert.Equal(2, await fx.Db.NotificationBroadcasts.CountAsync());

        using var retry = await PostBroadcastAsync(client, new
        {
            requestId = requestId,
            audience = "All",
            title = "\t" + new string('a', 200) + "  ",
            content = new string('b', 2000) + " "
        });
        await AssertSameBroadcastResultAsync(retry, routedResult);
        Assert.Equal(2, await fx.Db.NotificationBroadcasts.CountAsync());
    }

    private const string BroadcastPath = "/api/admin/notifications/broadcasts";

    private static object BroadcastBody(
        Guid requestId,
        string? audience = "All",
        string? title = "Team update",
        string? content = "Hello everyone") =>
        new { requestId, audience, title, content };

    private static Task<HttpResponseMessage> PostBroadcastAsync(HttpClient client, object body) =>
        client.PostAsync(BroadcastPath, JsonContent.Create(body));

    private static async Task AssertBroadcastResultAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = await ReadBodyAsync(response);
        var root = body.RootElement;
        Assert.Equal(JsonValueKind.Object, root.ValueKind);
        Assert.True(root.GetProperty("broadcastId").GetInt32() > 0);
        Assert.True(root.GetProperty("recipientCount").GetInt32() > 0);
        Assert.NotEqual(default(DateTime), root.GetProperty("createdAt").GetDateTime());
        Assert.False(root.TryGetProperty("success", out _));
        Assert.False(root.TryGetProperty("data", out _));
    }

    private static async Task AssertSameBroadcastResultAsync(
        HttpResponseMessage response, string expectedJson)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var expected = JsonDocument.Parse(expectedJson);
        using var actual = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var before = expected.RootElement;
        var after = actual.RootElement;
        Assert.Equal(before.GetProperty("broadcastId").GetInt32(), after.GetProperty("broadcastId").GetInt32());
        Assert.Equal(
            before.GetProperty("recipientCount").GetInt32(),
            after.GetProperty("recipientCount").GetInt32());
        var beforeAt = before.GetProperty("createdAt");
        var afterAt = after.GetProperty("createdAt");
        Assert.Equal(beforeAt.GetString(), afterAt.GetString());
        Assert.EndsWith("Z", beforeAt.GetString()!);
        Assert.EndsWith("Z", afterAt.GetString()!);
        Assert.Equal(DateTimeKind.Utc, beforeAt.GetDateTime().Kind);
        Assert.Equal(DateTimeKind.Utc, afterAt.GetDateTime().Kind);
    }

    private static async Task AssertErrorArrayAsync(
        HttpResponseMessage response, HttpStatusCode status)
    {
        Assert.Equal(status, response.StatusCode);
        using var body = await ReadBodyAsync(response);
        Assert.Equal(JsonValueKind.Array, body.RootElement.ValueKind);
        Assert.NotEmpty(body.RootElement.EnumerateArray());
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
            .AddApplicationPart(typeof(ApiControllerBase).Assembly)
            .ConfigureApiBehaviorOptions(options =>
            {
                // Mirror Program.cs so automatic validation errors stay plain arrays.
                options.InvalidModelStateResponseFactory = context =>
                    new BadRequestObjectResult(context.ModelState.Values
                        .SelectMany(entry => entry.Errors)
                        .Select(error => string.IsNullOrWhiteSpace(error.ErrorMessage)
                            ? "The request is invalid."
                            : error.ErrorMessage)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToArray());
            });
        builder.Services.AddAuthentication("Bearer")
            .AddScheme<AuthenticationSchemeOptions, TestAuthenticationHandler>("Bearer", _ => { });
        builder.Services.AddAuthorization();
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddSingleton<AuthenticationStateProvider>(
            new TestFixture.TestAuthenticationStateProvider());
        builder.Services.AddSingleton<ApplicationDbContext>(fx.Db);
        builder.Services.AddScoped<IAdminAuditService, AdminAuditService>();
        builder.Services.AddSingleton<INotificationBroadcaster>(new RecordingBroadcaster());
        builder.Services.AddScoped<IAdminBroadcastService>(services => new TransactionalAdminBroadcastService(
            fx.Services.GetRequiredService<IServiceScopeFactory>(),
            services.GetRequiredService<IAdminAuditService>(),
            TimeProvider.System,
            services.GetRequiredService<INotificationBroadcaster>(),
            services.GetRequiredService<ILogger<TransactionalAdminBroadcastService>>()));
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

    private static HttpClient CreateClient(
        WebApplication app,
        string? userId = null,
        string? roles = null,
        string? email = null)
    {
        var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        if (userId is null)
            return client;

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "test");
        client.DefaultRequestHeaders.Add("X-Test-User-Id", userId);
        if (roles is not null)
            client.DefaultRequestHeaders.Add("X-Test-Roles", roles);
        if (email is not null)
            client.DefaultRequestHeaders.Add("X-Test-Email", email);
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
            var email = Request.Headers["X-Test-Email"].FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(email))
                claims.Add(new Claim(ClaimTypes.Email, email));

            var identity = new ClaimsIdentity(claims, Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(
                new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
        }
    }
}
