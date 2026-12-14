using System.Security.Claims;
using hotjob.DTOs.Authentication;
using hotjob.Services.Account;
using hotjob.Services.Common;
using hotjob.Services.Account.PasswordRecovery;
using hotjob.Services.Account.EmailVerification;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace hotjob.Controllers;

[ApiController]
[Route("api/account")]
public sealed class AccountController(IAccountService accountService) : ControllerBase
{
    [HttpPost("resend-verification")]
    [AllowAnonymous]
    public IActionResult ResendVerification(
        [FromBody] VerificationResendRequest? request,
        [FromServices] VerificationResendService resend)
    {
        var ip = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        return Ok(resend.Request(request?.Email, ip, $"{Request.Scheme}://{Request.Host}"));
    }

    /// <summary>Request a password reset link. Always returns a fixed generic notice.</summary>
    [HttpPost("forgot-password")]
    [AllowAnonymous]
    [ProducesResponseType(typeof(string), StatusCodes.Status200OK)]
    public async Task<IActionResult> ForgotPassword(
        [FromBody] ForgotPasswordRequest request,
        [FromServices] IPasswordResetService recovery,
        CancellationToken cancellationToken)
    {
        var baseUrl = $"{Request.Scheme}://{Request.Host}{Request.PathBase}/";
        await recovery.RequestPasswordResetAsync(request.Email, baseUrl, cancellationToken);
        return Ok(PasswordResetService.RequestNotice);
    }

    /// <summary>Consume a reset link. Retrying a successful reset returns the invalid-link error.</summary>
    [HttpPost("reset-password")]
    [AllowAnonymous]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(IReadOnlyList<string>), StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> ResetPassword(
        [FromBody] ResetPasswordRequest request,
        [FromServices] IPasswordResetService recovery,
        CancellationToken cancellationToken)
    {
        var result = await recovery.ResetPasswordAsync(request.Email, request.Token, request.NewPassword, cancellationToken);
        return result.Success ? NoContent() : MapError(result);
    }

    [HttpGet("profile")]
    [Authorize]
    [ProducesResponseType(typeof(ProfileResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(IReadOnlyList<string>), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(IReadOnlyList<string>), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetProfile(CancellationToken cancellationToken)
    {
        var userId = GetUserId();
        if (userId is null)
            return Unauthorized("Not authenticated.");

        return MapProfileResult(
            await accountService.GetProfileAsync(userId, cancellationToken));
    }

    /// <summary>Update editable profile fields. Email changes return 400 with "Changing email is not available yet".</summary>
    [HttpPut("profile")]
    [Authorize]
    [ProducesResponseType(typeof(ProfileResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(IReadOnlyList<string>), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(IReadOnlyList<string>), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(IReadOnlyList<string>), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(IReadOnlyList<string>), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> UpdateProfile(
        [FromBody] UpdateProfileRequest request,
        CancellationToken cancellationToken)
    {
        var userId = GetUserId();
        if (userId is null)
            return Unauthorized("Not authenticated.");

        return MapProfileResult(
            await accountService.UpdateProfileAsync(userId, request, cancellationToken));
    }

    [HttpPost("change-password")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(IReadOnlyList<string>), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(IReadOnlyList<string>), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(IReadOnlyList<string>), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ChangePassword(
        [FromBody] ChangePasswordRequest request,
        CancellationToken cancellationToken)
    {
        var userId = GetUserId();
        if (userId is null)
            return Unauthorized("Not authenticated.");

        var result = await accountService.ChangePasswordAsync(userId, request, cancellationToken);
        return result.Success ? NoContent() : MapError(result);
    }

    /// <summary>Register a Candidate or Employer account. Employer joins an existing company (CompanyProfileId) or creates one (CompanyName).</summary>
    /// <response code="201">Created. Returns user id, profile flags, company id.</response>
    /// <response code="400">Validation failed (email, password rules, company selection).</response>
    /// <response code="409">Company name already exists.</response>
    [HttpPost("register")]
    [AllowAnonymous]
    [EnableRateLimiting("auth")]
    [ProducesResponseType(typeof(RegisteredAccountResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(IReadOnlyList<string>), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(IReadOnlyList<string>), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Register(
        [FromBody] RegisterAccountRequest request,
        CancellationToken cancellationToken)
    {
        var result = await accountService.RegisterAsync(request, cancellationToken);

        if (result.Success)
        {
            return StatusCode(StatusCodes.Status201Created, result.Data);
        }

        return MapError(result);
    }

    /// <summary>Upgrade the signed-in user (candidate) to an employer without re-registering. Joins an existing company (CompanyProfileId) or creates one (CompanyName).</summary>
    /// <response code="200">Upgraded. Returns the refreshed profile.</response>
    /// <response code="400">Validation failed (company selection).</response>
    /// <response code="401">Not authenticated, or account disabled.</response>
    /// <response code="404">User or company not found.</response>
    /// <response code="409">Already an employer, company name taken, or company rejected.</response>
    [HttpPost("become-employer")]
    [Authorize]
    [ProducesResponseType(typeof(ProfileResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(IReadOnlyList<string>), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(IReadOnlyList<string>), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(IReadOnlyList<string>), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(IReadOnlyList<string>), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> BecomeEmployer(
        [FromBody] UpgradeToEmployerRequest request,
        CancellationToken cancellationToken)
    {
        var userId = GetUserId();
        if (userId is null)
            return Unauthorized("Not authenticated.");

        return MapProfileResult(
            await accountService.UpgradeToEmployerAsync(userId, request, cancellationToken));
    }

    private string? GetUserId() =>
        User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub");
    private static IActionResult MapProfileResult(ServiceResult<ProfileResponse> result) =>
        result.Success ? new OkObjectResult(result.Data) : MapError(result);

    private static IActionResult MapError(ServiceResult result) =>
        result.ErrorType switch
        {
            ServiceErrorType.Conflict => new ConflictObjectResult(result.Errors),
            ServiceErrorType.NotFound => new NotFoundObjectResult(result.Errors),
            ServiceErrorType.Unauthorized => new UnauthorizedObjectResult(result.Errors),
            ServiceErrorType.ServiceUnavailable => new ObjectResult(result.Errors) { StatusCode = StatusCodes.Status503ServiceUnavailable },
            _ => new BadRequestObjectResult(result.Errors)
        };
}
