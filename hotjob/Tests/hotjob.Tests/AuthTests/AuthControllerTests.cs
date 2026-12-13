using System.Security.Claims;
using HotJob.Dtos;
using hotjob.Controllers;
using hotjob.DTOs.Authentication;
using hotjob.Services.Authentication;
using hotjob.Services.Common;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;

namespace hotjob.Tests;

public sealed class AuthControllerTests
{
    private static AuthTokens SampleTokens(string refresh = "raw-refresh-token") => new(
        "access.jwt.token",
        new DateTime(2026, 9, 21, 12, 0, 0, DateTimeKind.Utc),
        refresh,
        new DateTime(2026, 9, 28, 12, 0, 0, DateTimeKind.Utc),
        "user-1",
        "user@example.com",
        ["Candidate"])
    {
        DisplayName = "Display Name"
    };

    private sealed class StubAuthService : IAuthService
    {
        public ServiceResult<AuthTokens> LoginResult { get; set; } = ServiceResult<AuthTokens>.Ok(SampleTokens());
        public ServiceResult<AuthTokens> RefreshResult { get; set; } = ServiceResult<AuthTokens>.Ok(SampleTokens("rotated"));
        public ServiceResult<AuthTokens> GetSessionResult { get; set; } = ServiceResult<AuthTokens>.Ok(SampleTokens("session-cookie"));
        public ServiceResult LogoutResult { get; set; } = ServiceResult.Ok();

        public string? SeenLoginEmail;
        public string? SeenRefreshToken;
        public string? SeenSessionToken;
        public string? SeenLogoutCookie;
        public string? SeenLogoutUserId;
        public bool GoogleCalled;

        public Task<ServiceResult<AuthTokens>> LoginAsync(LoginRequest request, CancellationToken cancellationToken = default)
        {
            SeenLoginEmail = request?.Email;
            return Task.FromResult(LoginResult);
        }

        public Task<ServiceResult<AuthTokens>> LoginWithGoogleAsync(
            string? providerKey, string? email, string? displayName, CancellationToken cancellationToken = default)
        {
            GoogleCalled = true;
            return Task.FromResult(ServiceResult<AuthTokens>.Ok(SampleTokens()));
        }

        public Task<ServiceResult<AuthTokens>> RefreshAsync(string? rawRefreshToken, CancellationToken cancellationToken = default)
        {
            SeenRefreshToken = rawRefreshToken;
            return Task.FromResult(RefreshResult);
        }

        public Task<ServiceResult<AuthTokens>> GetSessionAsync(string? rawRefreshToken, CancellationToken cancellationToken = default)
        {
            SeenSessionToken = rawRefreshToken;
            return Task.FromResult(GetSessionResult);
        }

        public Task<ServiceResult> LogoutAsync(string? rawRefreshToken, string? currentUserId, CancellationToken cancellationToken = default)
        {
            SeenLogoutCookie = rawRefreshToken;
            SeenLogoutUserId = currentUserId;
            return Task.FromResult(LogoutResult);
        }
    }

    private sealed class ExternalAuthentication(ClaimsPrincipal principal) : IAuthenticationService
    {
        public Task<AuthenticateResult> AuthenticateAsync(HttpContext context, string? scheme) =>
            Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, IdentityConstants.ExternalScheme)));
        public Task SignOutAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) => Task.CompletedTask;
        public Task ChallengeAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) => throw new NotSupportedException();
        public Task ForbidAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) => throw new NotSupportedException();
        public Task SignInAsync(HttpContext context, string? scheme, ClaimsPrincipal principal, AuthenticationProperties? properties) => throw new NotSupportedException();
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("false", false)]
    [InlineData("not-a-boolean", false)]
    [InlineData("true", true)]
    [InlineData("True", true)]
    public async Task GoogleCallback_RequiresExplicitVerifiedClaim(string? verified, bool accepted)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, "google-id"),
            new(ClaimTypes.Email, "google@example.test")
        };
        if (verified is not null) claims.Add(new Claim("email_verified", verified));
        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, "Google"));
        var stub = new StubAuthService();
        var controller = CreateController(stub);
        controller.HttpContext.RequestServices = new ServiceCollection()
            .AddSingleton<IAuthenticationService>(new ExternalAuthentication(principal))
            .BuildServiceProvider();

        var action = Assert.IsType<RedirectResult>(await controller.GoogleCallback(CancellationToken.None));
        Assert.Equal(accepted, stub.GoogleCalled);
        Assert.Equal(accepted ? "/" : "/login?googleError=failed", action.Url);
        Assert.Equal(accepted, !string.IsNullOrEmpty(GetSetCookie(controller)));
    }

    private static AuthController CreateController(
        StubAuthService stub,
        string? cookie = null,
        ClaimsPrincipal? user = null,
        bool isHttps = false,
        IConfiguration? configuration = null)
    {
        var controller = new AuthController(
            stub,
            configuration ?? new ConfigurationBuilder().Build(),
            NullLogger<AuthController>.Instance);
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Scheme = isHttps ? "https" : "http";
        if (cookie is not null)
        {
            httpContext.Request.Headers.Cookie = $"{AuthController.RefreshCookieName}={cookie}";
        }

        httpContext.User = user ?? new ClaimsPrincipal();
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
        return controller;
    }

    private static string? GetSetCookie(AuthController controller, string headerName = "Set-Cookie")
    {
        controller.Response.Headers.TryGetValue(headerName, out var values);
        return values.ToString();
    }

    [Fact]
    public async Task Login_Success_Returns200_WithBody_AndSetsHttpOnlyCookie()
    {
        var stub = new StubAuthService();
        var controller = CreateController(stub);

        var action = await controller.Login(
            new LoginRequest { Email = "user@example.com", Password = "Str0ng!Pass1" },
            CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(action);
        var body = Assert.IsType<AuthResponse>(ok.Value);
        Assert.Equal("access.jwt.token", body.AccessToken);
        Assert.Equal("user-1", body.UserId);
        Assert.Equal("user@example.com", body.Email);
        Assert.Equal("Display Name", body.DisplayName);
        // Response body must never contain the refresh token (cookie-only transport).
        Assert.DoesNotContain("raw-refresh-token", System.Text.Json.JsonSerializer.Serialize(body));

        var setCookie = GetSetCookie(controller);
        Assert.NotNull(setCookie);
        Assert.Contains($"{AuthController.RefreshCookieName}=raw-refresh-token", setCookie);
        Assert.Contains("httponly", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("path=/api/auth", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=lax", setCookie, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Login_Success_OverHttps_SetsSecureCookie()
    {
        var stub = new StubAuthService();
        var controller = CreateController(stub, isHttps: true);

        await controller.Login(new LoginRequest { Email = "u@e.c", Password = "p" }, CancellationToken.None);

        var setCookie = GetSetCookie(controller);
        Assert.NotNull(setCookie);
        Assert.Contains("secure", setCookie, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Login_Failure_MapsUnauthorized_NoCookie()
    {
        var stub = new StubAuthService
        {
            LoginResult = ServiceResult<AuthTokens>.Fail(ServiceErrorType.Unauthorized, "Invalid email or password.")
        };
        var controller = CreateController(stub);

        var action = await controller.Login(new LoginRequest { Email = "u@e.c", Password = "x" }, CancellationToken.None);

        var unauthorized = Assert.IsType<UnauthorizedObjectResult>(action);
        Assert.Equal(StatusCodes.Status401Unauthorized, unauthorized.StatusCode);
        Assert.True(string.IsNullOrEmpty(GetSetCookie(controller)));
    }

    [Fact]
    public async Task Refresh_PrefersCookieOverBody()
    {
        var stub = new StubAuthService();
        var controller = CreateController(stub, cookie: "cookie-token");

        var action = await controller.Refresh(new RefreshRequest { RefreshToken = "body-token" }, CancellationToken.None);

        Assert.IsType<OkObjectResult>(action);
        Assert.Equal("cookie-token", stub.SeenRefreshToken);
        var setCookie = GetSetCookie(controller);
        Assert.NotNull(setCookie);
        Assert.Contains("rotated", setCookie);
    }

    [Fact]
    public async Task Refresh_FallsBackToBody_WhenNoCookie()
    {
        var stub = new StubAuthService();
        var controller = CreateController(stub);

        await controller.Refresh(new RefreshRequest { RefreshToken = "body-token" }, CancellationToken.None);

        Assert.Equal("body-token", stub.SeenRefreshToken);
    }

    [Fact]
    public async Task Refresh_MissingEverywhere_ForwardsNull()
    {
        var stub = new StubAuthService
        {
            RefreshResult = ServiceResult<AuthTokens>.Fail(ServiceErrorType.Unauthorized, "Refresh token is required.")
        };
        var controller = CreateController(stub);

        var action = await controller.Refresh(new RefreshRequest(), CancellationToken.None);

        Assert.IsType<UnauthorizedObjectResult>(action);
        Assert.Null(stub.SeenRefreshToken);
    }

    [Fact]
    public async Task Refresh_NullBody_StillReadsCookie()
    {
        var stub = new StubAuthService();
        var controller = CreateController(stub, cookie: "cookie-token");

        var action = await controller.Refresh(null, CancellationToken.None);

        Assert.IsType<OkObjectResult>(action);
        Assert.Equal("cookie-token", stub.SeenRefreshToken);
    }

    [Fact]
    public async Task Logout_Success_Returns204_ClearsCookie_ForwardsIdentity()
    {
        var stub = new StubAuthService();
        var identity = new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "user-9")], "jwt");
        var controller = CreateController(stub, cookie: "cookie-token", user: new ClaimsPrincipal(identity));

        var action = await controller.Logout(CancellationToken.None);

        Assert.IsType<NoContentResult>(action);
        Assert.Equal("cookie-token", stub.SeenLogoutCookie);
        Assert.Equal("user-9", stub.SeenLogoutUserId);
        var setCookie = GetSetCookie(controller);
        Assert.NotNull(setCookie);
        Assert.Contains(AuthController.RefreshCookieName, setCookie);
        Assert.Contains("expires=", setCookie, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Logout_Unauthenticated_Returns401_StillClearsCookie()
    {
        var stub = new StubAuthService
        {
            LogoutResult = ServiceResult.Fail(ServiceErrorType.Unauthorized, "Not authenticated.")
        };
        var controller = CreateController(stub);

        var action = await controller.Logout(CancellationToken.None);

        Assert.IsType<UnauthorizedObjectResult>(action);
        Assert.NotNull(GetSetCookie(controller));
    }

    [Fact]
    public void GoogleLogin_WithoutConfiguration_RedirectsToLoginError()
    {
        var controller = CreateController(new StubAuthService());

        var result = controller.GoogleLogin();

        var redirect = Assert.IsType<RedirectResult>(result);
        Assert.Equal("/login?googleError=unavailable", redirect.Url);
    }

    [Fact]
    public void GoogleLogin_WithConfiguration_ChallengesGoogleScheme()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Google:ClientId"] = "client-id",
                ["Google:ClientSecret"] = "client-secret"
            })
            .Build();
        var controller = CreateController(new StubAuthService(), configuration: configuration);

        var result = controller.GoogleLogin();

        var challenge = Assert.IsType<ChallengeResult>(result);
        Assert.Contains("Google", challenge.AuthenticationSchemes);
        Assert.Equal("/api/auth/google/callback", challenge.Properties?.RedirectUri);
    }

    [Fact]
    public async Task Logout_ForwardsCancellationToken()
    {
        var stub = new StubAuthService();
        var controller = CreateController(stub);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        CancellationToken? seen = null;
        var capturing = new TokenCapturingAuthService(ct => seen = ct);
        var capturingController = new AuthController(
            capturing,
            new ConfigurationBuilder().Build(),
            NullLogger<AuthController>.Instance);
        capturingController.ControllerContext = controller.ControllerContext;

        await capturingController.Logout(cts.Token);

        Assert.True(seen?.IsCancellationRequested);
    }

    [Fact]
    public async Task Me_WithValidCookie_Returns200_DisplayName_NoRefreshTokenInBody()
    {
        var stub = new StubAuthService();
        var controller = CreateController(stub, cookie: "session-cookie");

        var action = await controller.Me(CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(action);
        var body = Assert.IsType<AuthResponse>(ok.Value);
        Assert.Equal("session-cookie", stub.SeenSessionToken);
        Assert.Equal("user-1", body.UserId);
        Assert.Equal("Display Name", body.DisplayName);
        Assert.Equal("no-store", controller.Response.Headers["Cache-Control"].ToString());
        // The refresh token must never leak into the JSON body (HttpOnly cookie only).
        Assert.DoesNotContain("session-cookie", System.Text.Json.JsonSerializer.Serialize(body));
    }

    [Fact]
    public void AuthController_HasValidationEnvelope()
    {
        Assert.Single(typeof(AuthController).GetCustomAttributes(typeof(ApiValidationEnvelopeAttribute), inherit: false));

        var httpContext = new DefaultHttpContext();
        var context = new ActionExecutingContext(
            new ActionContext(httpContext, new RouteData(), new ActionDescriptor()),
            [], new Dictionary<string, object?>(), new object());
        context.ModelState.AddModelError("Email", "The Email field is required.");

        new ApiValidationEnvelopeAttribute().OnActionExecuting(context);

        var badRequest = Assert.IsType<BadRequestObjectResult>(context.Result);
        var envelope = Assert.IsType<ApiResponse<object>>(badRequest.Value);
        Assert.False(envelope.Success);
        Assert.Contains("The Email field is required.", envelope.Errors);
    }

    [Fact]
    public async Task Me_WithoutCookie_Returns401_ForwardsNull()
    {
        var stub = new StubAuthService
        {
            GetSessionResult = ServiceResult<AuthTokens>.Fail(ServiceErrorType.Unauthorized, "Not authenticated.")
        };
        var controller = CreateController(stub);

        var action = await controller.Me(CancellationToken.None);

        Assert.IsType<UnauthorizedObjectResult>(action);
        Assert.Null(stub.SeenSessionToken);
        Assert.Equal("no-store", controller.Response.Headers["Cache-Control"].ToString());
    }

    [Fact]
    public async Task Session_WithValidCookie_Returns200Authenticated_NoRefreshTokenInBody()
    {
        var stub = new StubAuthService();
        var controller = CreateController(stub, cookie: "session-cookie");

        var action = await controller.Session(CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(action);
        Assert.Equal(StatusCodes.Status200OK, ok.StatusCode);
        var body = Assert.IsType<SessionResponse>(ok.Value);
        Assert.True(body.Authenticated);
        Assert.Equal("session-cookie", stub.SeenSessionToken);
        Assert.NotNull(body.Session);
        Assert.Equal("access.jwt.token", body.Session.AccessToken);
        Assert.Equal("user-1", body.Session.UserId);
        Assert.Equal("user@example.com", body.Session.Email);
        Assert.Equal("Display Name", body.Session.DisplayName);
        // The refresh token must never leak into the JSON body (HttpOnly cookie only).
        Assert.DoesNotContain("session-cookie", System.Text.Json.JsonSerializer.Serialize(body));
        // A 200 carrying a fresh access token must not be cached by the browser.
        Assert.Equal("no-store", controller.Response.Headers["Cache-Control"].ToString());
    }

    [Fact]
    public async Task Session_WithoutCookie_Returns200Unauthenticated_ForwardsNull()
    {
        var stub = new StubAuthService
        {
            GetSessionResult = ServiceResult<AuthTokens>.Fail(ServiceErrorType.Unauthorized, "Not authenticated.")
        };
        var controller = CreateController(stub);

        var action = await controller.Session(CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(action);
        Assert.Equal(StatusCodes.Status200OK, ok.StatusCode);
        var body = Assert.IsType<SessionResponse>(ok.Value);
        Assert.False(body.Authenticated);
        Assert.Null(body.Session);
        Assert.Null(stub.SeenSessionToken);
    }

    [Fact]
    public async Task Session_WithInvalidCookie_Returns200Unauthenticated_NoReasonExposed()
    {
        var stub = new StubAuthService
        {
            GetSessionResult = ServiceResult<AuthTokens>.Fail(ServiceErrorType.Unauthorized, "Invalid refresh token.")
        };
        var controller = CreateController(stub, cookie: "not-a-real-token");

        var action = await controller.Session(CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(action);
        Assert.Equal(StatusCodes.Status200OK, ok.StatusCode);
        var body = Assert.IsType<SessionResponse>(ok.Value);
        Assert.False(body.Authenticated);
        Assert.Null(body.Session);
        Assert.Equal("not-a-real-token", stub.SeenSessionToken);
        // Failure reasons are not exposed to anonymous probes (no account/session enumeration).
        var serialized = System.Text.Json.JsonSerializer.Serialize(body);
        Assert.DoesNotContain("Invalid refresh token.", serialized);
        Assert.DoesNotContain("not-a-real-token", serialized);
    }

    private sealed class TokenCapturingAuthService(Action<CancellationToken> capture) : IAuthService
    {
        public Task<ServiceResult<AuthTokens>> LoginAsync(LoginRequest request, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();
        public Task<ServiceResult<AuthTokens>> LoginWithGoogleAsync(
            string? providerKey, string? email, string? displayName, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();
        public Task<ServiceResult<AuthTokens>> RefreshAsync(string? rawRefreshToken, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();
        public Task<ServiceResult<AuthTokens>> GetSessionAsync(string? rawRefreshToken, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();
        public Task<ServiceResult> LogoutAsync(string? rawRefreshToken, string? currentUserId, CancellationToken cancellationToken = default)
        {
            capture(cancellationToken);
            return Task.FromResult(ServiceResult.Ok());
        }
    }
}
