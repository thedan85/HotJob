using hotjob.DTOs.Admin;
using hotjob.Services.Admin;
using Microsoft.AspNetCore.Mvc;

namespace hotjob.Controllers.Admin;

/// <summary>Admin announcements to groups of users (admin only).</summary>
[ApiController]
[Route("api/admin/broadcasts")]
public sealed class BroadcastAdminController(IAdminAnnouncementService broadcastService) : AdminControllerBase
{
    /// <summary>How many active accounts the audience reaches right now.</summary>
    [HttpGet("recipients")]
    [ProducesResponseType(typeof(int), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> CountRecipients(
        [FromQuery] BroadcastAudience audience,
        [FromQuery] int? companyId,
        CancellationToken cancellationToken) =>
        OkOrFailure(await broadcastService.CountRecipientsAsync(audience, companyId, cancellationToken));

    [HttpPost]
    [ProducesResponseType(typeof(AdminBroadcastResultDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Send([FromBody] AdminBroadcastRequest request, CancellationToken cancellationToken) =>
        CurrentAdminUserId is null
            ? MissingAdminIdentity()
            : OkOrFailure(await broadcastService.SendAsync(request, cancellationToken));
}
