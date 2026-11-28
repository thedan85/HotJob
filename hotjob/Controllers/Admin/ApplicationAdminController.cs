using hotjob.DTOs.Admin;
using hotjob.DTOs.Common;
using hotjob.Models.Application;
using hotjob.Services.Admin;
using Microsoft.AspNetCore.Mvc;

namespace hotjob.Controllers.Admin;

/// <summary>Read-only application records for disputes, and candidate data erasure (admin only).</summary>
[ApiController]
[Route("api/admin")]
public sealed class ApplicationAdminController(
    IAdminApplicationService applicationService,
    IAdminPrivacyService privacyService) : AdminControllerBase
{
    [HttpGet("applications")]
    [ProducesResponseType(typeof(PagedResponse<AdminApplicationListItemDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> ListApplications(
        [FromQuery] string? search = null,
        [FromQuery] ApplicationStatus? status = null,
        [FromQuery] int? companyId = null,
        [FromQuery] int? jobId = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        CancellationToken cancellationToken = default) =>
        OkOrFailure(await applicationService.ListAsync(new AdminApplicationQuery
        {
            Search = search,
            Status = status,
            CompanyId = companyId,
            JobId = jobId,
            Page = page,
            PageSize = pageSize
        }, cancellationToken));

    [HttpGet("applications/{id:int}")]
    [ProducesResponseType(typeof(AdminApplicationDetailDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetApplication(int id, CancellationToken cancellationToken) =>
        OkOrFailure(await applicationService.GetDetailAsync(id, cancellationToken));

    /// <summary>Irreversibly erases a candidate's personal data. The body must repeat the account email.</summary>
    [HttpPost("users/{userId}/anonymize")]
    [ProducesResponseType(typeof(AdminAnonymizeResultDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Anonymize(string userId, [FromBody] AdminAnonymizeRequest request, CancellationToken cancellationToken) =>
        CurrentAdminUserId is null
            ? MissingAdminIdentity()
            : OkOrFailure(await privacyService.AnonymizeCandidateAsync(userId, request.Reason, request.ConfirmEmail, cancellationToken));
}
