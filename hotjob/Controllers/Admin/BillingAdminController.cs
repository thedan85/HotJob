using hotjob.DTOs.Admin;
using hotjob.DTOs.Common;
using hotjob.Models.Billing;
using hotjob.Services.Admin;
using Microsoft.AspNetCore.Mvc;

namespace hotjob.Controllers.Admin;

/// <summary>Payments, plan catalogue and manual entitlement grants (admin only).</summary>
[ApiController]
[Route("api/admin/billing")]
public sealed class BillingAdminController(IAdminBillingService billingService) : AdminControllerBase
{
    /// <summary>Payments newest first. <paramref name="to"/> is exclusive.</summary>
    [HttpGet("payments")]
    [ProducesResponseType(typeof(PagedResponse<AdminPaymentListItemDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> ListPayments(
        [FromQuery] PaymentStatus? status = null,
        [FromQuery] PaymentPurpose? purpose = null,
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null,
        [FromQuery] string? search = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        CancellationToken cancellationToken = default) =>
        OkOrFailure(await billingService.ListPaymentsAsync(new AdminPaymentQuery
        {
            Status = status,
            Purpose = purpose,
            FromUtc = from,
            ToUtc = to,
            Search = search,
            Page = page,
            PageSize = pageSize
        }, cancellationToken));

    /// <summary>Refunds a paid VNPay payment in full and takes back the time it bought.</summary>
    [HttpPost("payments/{id:int}/refund")]
    [ProducesResponseType(typeof(AdminRefundResultDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> RefundPayment(int id, [FromBody] AdminRefundRequest request, CancellationToken cancellationToken) =>
        CurrentAdminUserId is null
            ? MissingAdminIdentity()
            : OkOrFailure(await billingService.RefundPaymentAsync(id, request.Reason, cancellationToken));

    /// <summary>Resumes a refund stuck in Refunding (crash/timeout), reusing its persisted VNPay request id.</summary>
    [HttpPost("payments/{id:int}/refund/resume")]
    [ProducesResponseType(typeof(AdminRefundResultDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> ResumeRefund(int id, [FromBody] AdminRefundRequest request, CancellationToken cancellationToken) =>
        CurrentAdminUserId is null
            ? MissingAdminIdentity()
            : OkOrFailure(await billingService.RefundPaymentAsync(id, request.Reason, cancellationToken));

    [HttpGet("plans")]
    [ProducesResponseType(typeof(IReadOnlyList<AdminPlanDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> ListPlans(CancellationToken cancellationToken) =>
        OkOrFailure(await billingService.ListPlansAsync(cancellationToken));

    [HttpPut("plans/{id:int}")]
    [ProducesResponseType(typeof(AdminPlanDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UpdatePlan(int id, [FromBody] UpdatePlanRequest request, CancellationToken cancellationToken) =>
        CurrentAdminUserId is null
            ? MissingAdminIdentity()
            : OkOrFailure(await billingService.UpdatePlanAsync(id, request, cancellationToken));

    [HttpPost("companies/{id:int}/grant-plan")]
    [ProducesResponseType(typeof(AdminGrantResultDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GrantPlan(int id, [FromBody] AdminGrantPlanRequest request, CancellationToken cancellationToken) =>
        CurrentAdminUserId is null
            ? MissingAdminIdentity()
            : OkOrFailure(await billingService.GrantCompanyPlanAsync(id, request.PlanCode, request.Reason, cancellationToken, request.IdempotencyKey));

    /// <summary>Takes back the latest manual plan period for a company.</summary>
    [HttpPost("companies/{id:int}/revoke-plan")]
    [ProducesResponseType(typeof(AdminGrantResultDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> RevokePlan(int id, [FromBody] AdminRevokeRequest request, CancellationToken cancellationToken) =>
        CurrentAdminUserId is null
            ? MissingAdminIdentity()
            : OkOrFailure(await billingService.RevokeCompanyPlanAsync(id, request.Reason, cancellationToken));

    [HttpPost("jobs/{id:int}/feature")]
    [ProducesResponseType(typeof(AdminGrantResultDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Feature(int id, [FromBody] AdminGrantFeaturedRequest request, CancellationToken cancellationToken) =>
        CurrentAdminUserId is null
            ? MissingAdminIdentity()
            : OkOrFailure(await billingService.GrantFeaturedAsync(id, request.Days, request.Reason, cancellationToken, request.IdempotencyKey));

    [HttpPost("jobs/{id:int}/unfeature")]
    [ProducesResponseType(typeof(AdminGrantResultDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Unfeature(int id, [FromBody] AdminRevokeFeaturedRequest request, CancellationToken cancellationToken) =>
        CurrentAdminUserId is null
            ? MissingAdminIdentity()
            : OkOrFailure(await billingService.RevokeFeaturedAsync(id, request.Reason, cancellationToken));

    [HttpPost("users/{userId}/grant-premium")]
    [ProducesResponseType(typeof(AdminGrantResultDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GrantPremium(string userId, [FromBody] AdminGrantPlanRequest request, CancellationToken cancellationToken) =>
        CurrentAdminUserId is null
            ? MissingAdminIdentity()
            : OkOrFailure(await billingService.GrantCandidatePremiumAsync(userId, request.PlanCode, request.Reason, cancellationToken, request.IdempotencyKey));

    /// <summary>Takes back the latest manual Premium period for a candidate.</summary>
    [HttpPost("users/{userId}/revoke-premium")]
    [ProducesResponseType(typeof(AdminGrantResultDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> RevokePremium(string userId, [FromBody] AdminRevokeRequest request, CancellationToken cancellationToken) =>
        CurrentAdminUserId is null
            ? MissingAdminIdentity()
            : OkOrFailure(await billingService.RevokeCandidatePremiumAsync(userId, request.Reason, cancellationToken));
}
