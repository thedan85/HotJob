using hotjob.Components;
using hotjob.Data;
using hotjob.Middleware;
using hotjob.Models.Users;
using hotjob.Repositories.Company;
using hotjob.Repositories.Employer;
using hotjob.Repositories.Job;
using hotjob.Services.Company;
using hotjob.Services.Employer;
using hotjob.Services.Job;
using hotjob.Services.Account;
using hotjob.Services.Authentication;
using hotjob.Services.Billing;
using hotjob.Services.JobAlerts;
using hotjob.Services.ML;
using hotjob.Services.Notifications;
using hotjob.Swagger;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Google;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using hotjob.Configuration;
using System.Security.Cryptography;
using hotjob.Services.Email;
using hotjob.Services.Account.PasswordRecovery;
using hotjob.Services.Account.EmailVerification;

var builder = WebApplication.CreateBuilder(args);

DevelopmentEnvironmentFile.Load(builder.Configuration, builder.Environment, Directory.GetCurrentDirectory());
builder.Services.AddRecoveryEmail(builder.Configuration, builder.Environment);
builder.Services.AddPasswordRecovery(builder.Configuration);
builder.Services.AddScoped<IEmailVerificationService, EmailVerificationService>();
builder.Services.AddScoped<RegistrationVerificationDelivery>();
builder.Services.AddSingleton<VerificationResendQueue>();
builder.Services.AddSingleton(sp => new VerificationResendService(
    sp.GetRequiredService<VerificationResendQueue>(),
    new PasswordResetRateLimiter(sp.GetRequiredService<TimeProvider>()),
    sp.GetRequiredService<PublicBaseUrlProvider>(),
    sp.GetRequiredService<ILogger<VerificationResendService>>()));
builder.Services.AddHostedService<VerificationResendWorker>();

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();
builder.Services.AddControllers()
    .ConfigureApiBehaviorOptions(options =>
    {
        options.InvalidModelStateResponseFactory = context =>
            new BadRequestObjectResult(context.ModelState.Values
                .SelectMany(entry => entry.Errors)
                .Select(error => string.IsNullOrWhiteSpace(error.ErrorMessage)
                    ? "The request is invalid."
                    : error.ErrorMessage)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray());
    });
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new Microsoft.OpenApi.Models.OpenApiInfo
    {
        Title = "HotJob API",
        Version = "v1",
        Description = "Job Board + ATS backend: auth (2.1), employer job management (2.2), employer ATS (2.3)."
    });
    options.AddSecurityDefinition("Bearer", new Microsoft.OpenApi.Models.OpenApiSecurityScheme
    {
        Name = "Authorization",
        Type = Microsoft.OpenApi.Models.SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "JWT",
        In = Microsoft.OpenApi.Models.ParameterLocation.Header,
        Description = "Paste the access token from POST /api/auth/login. Example: Bearer eyJ..."
    });
    options.AddSecurityRequirement(new Microsoft.OpenApi.Models.OpenApiSecurityRequirement
    {
        {
            new Microsoft.OpenApi.Models.OpenApiSecurityScheme
            {
                Reference = new Microsoft.OpenApi.Models.OpenApiReference
                {
                    Type = Microsoft.OpenApi.Models.ReferenceType.SecurityScheme,
                    Id = "Bearer"
                }
            },
            Array.Empty<string>()
        }
    });
    options.SchemaFilter<RequestExampleSchemaFilter>();
    // Duplicate simple type names across namespaces need qualified schema ids.
    options.CustomSchemaIds(SchemaIds.GetId);
    var xml = Path.Combine(AppContext.BaseDirectory, $"{System.Reflection.Assembly.GetExecutingAssembly().GetName().Name}.xml");
    if (File.Exists(xml))
    {
        options.IncludeXmlComments(xml, includeControllerXmlComments: true);
    }
});
builder.Services.AddAuthorization();
builder.Services.AddAuthorizationCore();
builder.Services.AddAuthRateLimiter();
builder.Services.AddCascadingAuthenticationState();
builder.Services.AddHttpContextAccessor();
builder.Services.Configure<SeedOptions>(
    builder.Configuration.GetSection(SeedOptions.SectionName));
builder.Services.AddOptions<JwtOptions>()
    .Bind(builder.Configuration.GetSection(JwtOptions.SectionName))
    .ValidateDataAnnotations()
    .Validate(options => !string.IsNullOrEmpty(options.SecretKey) && options.SecretKey.Length >= 32,
        "Jwt:SecretKey must be at least 32 characters.")
    .ValidateOnStart();
builder.Services.AddOptions<VnPayOptions>()
    .Bind(builder.Configuration.GetSection(VnPayOptions.SectionName));
builder.Services.AddOptions<BillingOptions>()
    .Bind(builder.Configuration.GetSection(BillingOptions.SectionName))
    .ValidateDataAnnotations()
    .ValidateOnStart();
builder.Services.AddOptions<MatchScoreOptions>()
    .Bind(builder.Configuration.GetSection(MatchScoreOptions.SectionName))
    .ValidateDataAnnotations()
    .ValidateOnStart();
builder.Services.AddOptions<JobAlertsOptions>()
    .Bind(builder.Configuration.GetSection(JobAlertsOptions.SectionName))
    .ValidateDataAnnotations()
    .ValidateOnStart();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<INotificationRealtime, NotificationRealtime>();
builder.Services.AddSingleton<INotificationBroadcaster, NotificationBroadcaster>();
builder.Services.AddExceptionHandler<ApiExceptionHandler>();
builder.Services.AddProblemDetails();

var jwtSection = builder.Configuration.GetSection(JwtOptions.SectionName);
var jwtSecret = jwtSection["SecretKey"]
    ?? throw new InvalidOperationException("Missing Jwt:SecretKey.");
var jwtIssuer = jwtSection["Issuer"];
var jwtAudience = jwtSection["Audience"];
builder.Services.AddIdentity<ApplicationUser, IdentityRole>(options =>
    {
        options.User.RequireUniqueEmail = true;
        options.Password.RequiredLength = 12;
        options.Password.RequireDigit = true;
        options.Password.RequireUppercase = true;
        options.Password.RequireLowercase = true;
        options.Password.RequireNonAlphanumeric = true;
    })
    .AddEntityFrameworkStores<ApplicationDbContext>()
    .AddDefaultTokenProviders();
// NB: AddIdentity registers cookie schemes as the default; JWT must be wired
// AFTER it so Bearer stays the default challenge for [Authorize] API endpoints.
builder.Services.AddAuthentication(options =>
    {
        options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
        options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
        options.DefaultScheme = JwtBearerDefaults.AuthenticationScheme;
    })
    .AddJwtBearer(options =>
    {
        // Same rules the Blazor circuit applies to tokens relayed through the browser.
        options.TokenValidationParameters = JwtValidation.Parameters(jwtSecret, jwtIssuer, jwtAudience);
        options.Events = new JwtBearerEvents
        {
            OnTokenValidated = hotjob.Services.Authentication.ActiveAccountTokenValidation.RejectInactiveAccountAsync
        };
    });

// Optional: password/JWT auth still works when Google credentials are absent.
var googleClientId = builder.Configuration["Google:ClientId"];
var googleClientSecret = builder.Configuration["Google:ClientSecret"];
if (!string.IsNullOrWhiteSpace(googleClientId) && !string.IsNullOrWhiteSpace(googleClientSecret))
{
    builder.Services.AddAuthentication()
        .AddGoogle(options =>
        {
            options.ClientId = googleClientId;
            options.ClientSecret = googleClientSecret;
            // Surface Google's verification flag so unverified emails cannot link accounts.
            options.ClaimActions.MapJsonKey("email_verified", "email_verified");
        });
}

var corsOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
builder.Services.AddCors(options =>
    options.AddPolicy("Frontend", policy => policy
        .WithOrigins(corsOrigins)
        .AllowAnyHeader()
        .AllowAnyMethod()
        .AllowCredentials()));

var connectionString = builder.Configuration.GetConnectionString("DefaultConnection")
    ?? throw new InvalidOperationException("Missing ConnectionStrings:DefaultConnection.");
var serverVersion = new MySqlServerVersion(new Version(8, 0, 36));
builder.Services.AddDbContext<ApplicationDbContext>(o =>
    o.UseMySql(connectionString, serverVersion));
builder.Services.AddScoped<IJobPostingRepository, JobPostingRepository>();
builder.Services.AddScoped<IApplicantRepository, ApplicantRepository>();
builder.Services.AddScoped<ICompanyRepository, CompanyRepository>();
builder.Services.AddScoped<hotjob.Services.Company.ICompanyService, hotjob.Services.Company.CompanyService>();
builder.Services.AddScoped<IJobService, JobService>();
builder.Services.AddHostedService<hotjob.Services.Job.JobExpiryService>();
builder.Services.AddHostedService<hotjob.Services.JobAlerts.JobAlertFanOutSweepService>();
builder.Services.AddHostedService<hotjob.Services.Billing.PaymentExpiryService>();
builder.Services.AddScoped<IApplicantService, ApplicantService>();
builder.Services.AddScoped<IInterviewService, InterviewService>();
builder.Services.AddScoped<INotificationService, NotificationService>();
builder.Services.AddScoped<hotjob.Services.Common.CircuitDbGate>();
builder.Services.AddScoped<hotjob.Services.Notifications.INotificationInboxService, hotjob.Services.Notifications.NotificationInboxService>();
builder.Services.AddScoped<hotjob.Services.Candidate.ICandidateService, hotjob.Services.Candidate.CandidateService>();
builder.Services.AddScoped<hotjob.Services.Candidate.NotificationFeed>();
builder.Services.AddScoped<hotjob.Services.Candidate.IResumeService, hotjob.Services.Candidate.ResumeService>();
builder.Services.AddResumeParsing(builder.Configuration);
builder.Services.AddScoped<hotjob.Services.Candidate.IApplicationService, hotjob.Services.Candidate.ApplicationService>();
builder.Services.AddSingleton<hotjob.Services.Candidate.ICvFileStorage>(services =>
    new hotjob.Services.Candidate.CvFileStorage(
        Path.Combine(builder.Environment.ContentRootPath, "App_Data", "cv"),
        services.GetRequiredService<ILogger<hotjob.Services.Candidate.CvFileStorage>>()));
builder.Services.AddScoped<IAccountService, AccountService>();
builder.Services.AddSingleton<hotjob.Services.Account.EmailChange.EmailChangeChallengeStore>();
builder.Services.AddScoped<hotjob.Services.Account.EmailChange.EmailChangeEmail>();
builder.Services.AddScoped<hotjob.Services.Account.EmailChange.IEmailChangeService, hotjob.Services.Account.EmailChange.EmailChangeService>();
builder.Services.AddScoped<ITokenService, TokenService>();
builder.Services.AddSingleton<hotjob.Services.Authentication.CvDownloadTicketService>(services =>
    new hotjob.Services.Authentication.CvDownloadTicketService(
        services.GetRequiredService<IOptions<JwtOptions>>(),
        services.GetRequiredService<TimeProvider>()));
builder.Services.AddScoped<IAuthService, AuthService>();
builder.Services.AddScoped<AuthSession>();
builder.Services.AddScoped<HotJobAuthStateProvider>();
builder.Services.AddScoped<AuthenticationStateProvider>(services =>
    services.GetRequiredService<HotJobAuthStateProvider>());
builder.Services.AddScoped<Microsoft.AspNetCore.Components.Server.Circuits.CircuitHandler,
    AccountStatusCircuitHandler>();
builder.Services.AddScoped<NotificationCircuitState>();
builder.Services.AddScoped<Microsoft.AspNetCore.Components.Server.Circuits.CircuitHandler,
    NotificationCircuitHandler>();
builder.Services.AddScoped<hotjob.Services.Employer.ICompanyService, hotjob.Services.Employer.CompanyService>();
builder.Services.AddScoped<hotjob.Services.Employer.ICandidateSearchService, hotjob.Services.Employer.CandidateSearchService>();
builder.Services.AddScoped<hotjob.Services.Admin.IAdminService, hotjob.Services.Admin.AdminService>();
builder.Services.AddScoped<hotjob.Services.Admin.IAdminAuditService, hotjob.Services.Admin.AdminAuditService>();
// Typed client: VnPayService calls the VNPay merchant web API for refunds.
builder.Services.AddHttpClient<IVnPayService, VnPayService>(client => client.Timeout = TimeSpan.FromSeconds(30));
builder.Services.AddScoped<IBillingService, BillingService>();
builder.Services.AddScoped<IEntitlementService, EntitlementService>();
builder.Services.AddScoped<ICandidatePremiumService, CandidatePremiumService>();
builder.Services.AddSingleton<IMatchModelStore>(services => new MatchModelStore(
    services.GetRequiredService<IOptions<MatchScoreOptions>>(),
    builder.Environment.ContentRootPath,
    services.GetRequiredService<ILogger<MatchModelStore>>()));
builder.Services.AddScoped<IMatchScoreService, MatchScoreService>();
builder.Services.AddScoped<ISyntheticMatchTrainingService, SyntheticMatchTrainingService>();
builder.Services.AddScoped<IJobAlertService, JobAlertService>();
builder.Services.AddScoped<hotjob.Services.Employer.IReviewService, hotjob.Services.Employer.ReviewService>();
builder.Services.AddScoped<hotjob.Services.Admin.IEmployerAdminService, hotjob.Services.Admin.EmployerAdminService>();
builder.Services.AddScoped<hotjob.Services.Admin.ICompanyAdminService, hotjob.Services.Admin.CompanyAdminService>();
builder.Services.AddScoped<hotjob.Services.Admin.IJobAdminService, hotjob.Services.Admin.JobAdminService>();
builder.Services.AddScoped<hotjob.Services.Admin.IAdminUserService, hotjob.Services.Admin.AdminUserService>();
builder.Services.AddScoped<hotjob.Services.Admin.IAdminReportService, hotjob.Services.Admin.AdminReportService>();
builder.Services.AddScoped<hotjob.Services.Admin.IAdminBillingService, hotjob.Services.Admin.AdminBillingService>();
builder.Services.AddScoped<hotjob.Services.Admin.ICategoryAdminService, hotjob.Services.Admin.CategoryAdminService>();
builder.Services.AddScoped<hotjob.Services.Admin.IAdminBroadcastService, hotjob.Services.Admin.TransactionalAdminBroadcastService>();
builder.Services.AddScoped<hotjob.Services.Admin.IAdminApplicationService, hotjob.Services.Admin.AdminApplicationService>();
builder.Services.AddScoped<hotjob.Services.Admin.IAdminPrivacyService, hotjob.Services.Admin.AdminPrivacyService>();
builder.Services.AddScoped<hotjob.Services.Admin.IReviewAdminService, hotjob.Services.Admin.ReviewAdminService>();

var app = builder.Build();

// CVs live in private storage now; move any legacy wwwroot uploads once so
// no file remains reachable as a static asset.
try
{
    var legacyRoot = Path.Combine(
        builder.Environment.WebRootPath ?? Path.Combine(builder.Environment.ContentRootPath, "wwwroot"),
        "uploads", "cv");
    var privateRoot = Path.Combine(builder.Environment.ContentRootPath, "App_Data", "cv");
    if (Directory.Exists(legacyRoot)
        && !string.Equals(Path.GetFullPath(legacyRoot), Path.GetFullPath(privateRoot), StringComparison.OrdinalIgnoreCase))
    {
        LegacyCvMigrator.Migrate(legacyRoot, privateRoot);
    }
}
catch (Exception exception)
{
    // Fail startup rather than serve with CVs still reachable as static files.
    throw new InvalidOperationException(
        "Legacy CV migration out of wwwroot failed; refusing to start with anonymously downloadable CVs.",
        exception);
}

await using (var scope = app.Services.CreateAsyncScope())
{
    var services = scope.ServiceProvider;
    var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger("StartupSeeding");
    var cancellationToken = app.Lifetime.ApplicationStopping;
    var db = services.GetRequiredService<ApplicationDbContext>();

    await db.Database.MigrateAsync(cancellationToken);

    try
    {
        var matchScoreService = services.GetRequiredService<hotjob.Services.ML.IMatchScoreService>();
        if (matchScoreService is hotjob.Services.ML.MatchScoreService concreteMatchScoreService)
        {
            await concreteMatchScoreService.ReconcileModelFileAsync(cancellationToken);
        }
    }
    catch (Exception exception) when (exception is not OperationCanceledException)
    {
        // Weighted coverage serves without a model; never crash-loop startup over it.
        logger.LogCritical(exception, "Match model reconciliation failed; continuing startup without the model signal.");
    }

    await DatabaseSeeder.SeedAsync(
        db,
        logger,
        cancellationToken);
    // Roles always seed so a fresh database is usable (registration self-creates
    // Candidate/Employer, but nobody creates Admin). Admin USERS are gated:
    // Development, or a one-off production bootstrap - run once with
    // Seed:Enabled=true and Seed__Admins__0__Email/__Password supplied from the
    // environment, then restart with Seed:Enabled=false. The demo dataset
    // (configured demo users fall back to known dev defaults if copied) seeds
    // ONLY in Development: keep Seed:Demo passwords empty outside Development.
    await IdentitySeeder.SeedRolesAsync(
        services.GetRequiredService<RoleManager<IdentityRole>>(),
        logger,
        cancellationToken);
    var seedOptions = services.GetRequiredService<IOptions<SeedOptions>>().Value;
    if (app.Environment.IsDevelopment() || seedOptions.Enabled)
    {
        await IdentitySeeder.SeedAsync(
            services.GetRequiredService<RoleManager<IdentityRole>>(),
            services.GetRequiredService<UserManager<ApplicationUser>>(),
                db,
            seedOptions,
            logger,
            cancellationToken);
    }
    else
    {
        logger.LogInformation("Admin user seeding skipped: not Development and Seed:Enabled is false. For first-admin bootstrap, run once with Seed:Enabled=true.");
    }

    if (app.Environment.IsDevelopment())
    {
        await DemoSeeder.SeedAsync(
            db,
            services.GetRequiredService<UserManager<ApplicationUser>>(),
            services.GetRequiredService<RoleManager<IdentityRole>>(),
            seedOptions,
            logger,
            cancellationToken,
            seedCatalog: true);
    }
}

// Configure the HTTP request pipeline.
// Opt-in trusted-proxy handling (default off): enable ForwardedHeaders with
// KnownProxies/KnownNetworks naming the actual proxy hops before any
// proxied deploy. Never trust-all. Runs first so RemoteIpAddress is the
// real client IP when rate limiting partitions by IP.
app.UseAuthForwardedHeaders(builder.Configuration);
if (!app.Environment.IsDevelopment())
{
    app.UseWhen(
        context => !context.Request.Path.StartsWithSegments("/api"),
        branch => branch.UseExceptionHandler("/Error", createScopeForErrors: true));
    // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
    app.UseHsts();
}
app.UseWhen(
    context => !context.Request.Path.StartsWithSegments("/api"),
    branch => branch.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true));
// The re-execute branch above does not fire for unmatched Razor routes (empty 404s
// reach the browser untouched), so route those to the NotFound page explicitly.
app.UseStatusCodePages(async context =>
{
    if (context.HttpContext.Response.StatusCode == StatusCodes.Status404NotFound
        && !context.HttpContext.Request.Path.StartsWithSegments("/api"))
    {
        context.HttpContext.Response.Redirect("/not-found");
    }
});
app.UseHttpsRedirection();
// ponytail: MapStaticAssets only serves build-time assets; runtime CV uploads need classic static files.
app.UseStaticFiles();

app.UseExceptionHandler();

app.UseCors("Frontend");
app.UseAuthentication();
app.UseAuthorization();
app.UseAuthEmailPartition();
app.UseRateLimiter();
app.UseAntiforgery();

app.MapControllers();
// The job board lives at /jobs; keep the legacy /it-jobs URL working.
app.MapGet("/it-jobs", context =>
{
    context.Response.Redirect($"/jobs{context.Request.QueryString.Value}", permanent: true);
    return Task.CompletedTask;
});
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}
app.MapStaticAssets();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.Run();

internal static class LegacyCvMigrator
{
    public static void Migrate(string legacyRoot, string privateRoot)
    {
        foreach (var legacyFile in Directory.EnumerateFiles(legacyRoot, "*", SearchOption.AllDirectories))
        {
            var destination = Path.Combine(privateRoot, Path.GetRelativePath(legacyRoot, legacyFile));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            if (!File.Exists(destination))
            {
                File.Move(legacyFile, destination);
            }
            else if (SameContentHash(destination, legacyFile))
            {
                // Destination was already migrated by an earlier partial run:
                // verify by SHA256 (same length is not enough), then remove
                // the anonymously served copy.
                File.Delete(legacyFile);
            }
            else
            {
                throw new InvalidOperationException(
                    $"CV migration destination already exists with different content: {destination}");
            }
        }

        if (Directory.EnumerateFiles(legacyRoot, "*", SearchOption.AllDirectories).Any())
            throw new InvalidOperationException("Legacy CV files remain under wwwroot after migration.");
    }

    private static bool SameContentHash(string firstPath, string secondPath)
    {
        if (new FileInfo(firstPath).Length != new FileInfo(secondPath).Length)
            return false;
        return HashFile(firstPath).AsSpan().SequenceEqual(HashFile(secondPath));
    }

    private static byte[] HashFile(string path)
    {
        using var stream = File.OpenRead(path);
        return SHA256.HashData(stream);
    }
}
