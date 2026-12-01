using System.Security.Claims;
using HotJob.Dtos;
using hotjob.DTOs.Job;
using hotjob.DTOs.Notifications;
using hotjob.Services.Notifications;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace hotjob.Controllers;

/// <summary>Personal inbox for every active signed-in account, not only candidates.</summary>
[ApiController]
[Route("api/notifications")]
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public sealed class NotificationsController(INotificationInboxService notifications) : ApiControllerBase
{
    /// <summary>One page of the caller's own notifications.</summary>
    /// <response code="200">Paged notification list.</response>
    /// <response code="401">Not signed in or account inactive.</response>
    [HttpGet]
    [ProducesResponseType(typeof(ApiResponse<PagedResponse<NotificationDto>>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> List(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        CancellationToken cancellationToken = default)
    {
        var result = await notifications.ListAsync(CurrentUserId(), page, pageSize, cancellationToken);
        return FromResult(result);
    }

    /// <summary>Unread count across the caller's own notifications.</summary>
    /// <response code="200">Unread count.</response>
    /// <response code="401">Not signed in or account inactive.</response>
    [HttpGet("unread-count")]
    [ProducesResponseType(typeof(ApiResponse<int>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> UnreadCount(CancellationToken cancellationToken)
    {
        var result = await notifications.UnreadCountAsync(CurrentUserId(), cancellationToken);
        return FromResult(result);
    }

    /// <summary>Marks one of the caller's own notifications read.</summary>
    /// <response code="200">The marked notification.</response>
    /// <response code="401">Not signed in or account inactive.</response>
    /// <response code="404">Missing, foreign-owned, or JobAlert notification.</response>
    [HttpPut("{id:int}/read")]
    [ProducesResponseType(typeof(ApiResponse<NotificationDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> MarkRead(int id, CancellationToken cancellationToken)
    {
        var result = await notifications.MarkReadAsync(CurrentUserId(), id, cancellationToken);
        return FromResult(result);
    }

    /// <summary>Marks every unread notification for the caller read; JobAlerts stay untouched.</summary>
    /// <response code="200">Number of notifications marked read.</response>
    /// <response code="401">Not signed in or account inactive.</response>
    [HttpPut("read-all")]
    [ProducesResponseType(typeof(ApiResponse<int>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> MarkAllRead(CancellationToken cancellationToken)
    {
        var result = await notifications.MarkAllReadAsync(CurrentUserId(), cancellationToken);
        return FromResult(result);
    }

    private string? CurrentUserId() =>
        User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub");
}
