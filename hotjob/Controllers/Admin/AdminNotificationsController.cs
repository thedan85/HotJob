using hotjob.DTOs.Notifications;
using hotjob.Services.Admin;
using Microsoft.AspNetCore.Mvc;

namespace hotjob.Controllers.Admin;

/// <summary>
/// Admin broadcast API. The sender gets the acting admin from the authenticated request;
/// no actor or recipient identifiers are accepted from the body.
/// </summary>
[ApiController]
[Route("api/admin/notifications")]
public sealed class AdminNotificationsController(IAdminBroadcastService broadcasts) : AdminControllerBase
{
    /// <summary>Sends one broadcast; same-key retries replay the committed result.</summary>
    [HttpPost("broadcasts")]
    public async Task<IActionResult> Broadcast(
        [FromBody] CreateBroadcastRequest request,
        CancellationToken cancellationToken) =>
        OkOrFailure(await broadcasts.SendAsync(request, cancellationToken));

    /// <summary>Counts active recipients for an audience without sending anything.</summary>
    [HttpGet("broadcasts/recipients")]
    [ProducesResponseType(typeof(int), StatusCodes.Status200OK)]
    public async Task<IActionResult> CountRecipients(
        [FromQuery] string? audience = null,
        [FromQuery] int? companyId = null,
        CancellationToken cancellationToken = default) =>
        OkOrFailure(await broadcasts.CountRecipientsAsync(audience, companyId, cancellationToken));
}
