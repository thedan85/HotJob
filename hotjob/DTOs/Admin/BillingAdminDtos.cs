using System.ComponentModel.DataAnnotations;
using hotjob.Models.Billing;

namespace hotjob.DTOs.Admin;

/// <summary>Filters for the admin payment list. Every field is optional.</summary>
public sealed class AdminPaymentQuery
{
    public PaymentStatus? Status { get; init; }

    public PaymentPurpose? Purpose { get; init; }

    /// <summary>Inclusive lower bound on <c>CreatedAt</c> (UTC).</summary>
    public DateTime? FromUtc { get; init; }

    /// <summary>Exclusive upper bound on <c>CreatedAt</c> (UTC).</summary>
    public DateTime? ToUtc { get; init; }

    /// <summary>Matches the VNPay reference or the payer's email.</summary>
    public string? Search { get; init; }

    public int Page { get; init; } = 1;

    public int PageSize { get; init; } = 20;
}

public sealed record AdminPaymentListItemDto(
    int Id,
    DateTime CreatedAt,
    DateTime? PaidAt,
    string Status,
    string Purpose,
    decimal Amount,
    string VnpTxnRef,
    string PayerEmail,
    int? CompanyId,
    string? CompanyName,
    int? CandidateId,
    string? CandidateName,
    string? CandidateUserId,
    string? PlanName,
    int? JobId,
    string? JobTitle,
    string? VnpResponseCode,
    string? VnpBankCode,
    string? VnpTransactionNo,
    string? Note,
    bool IsManualGrant,
    DateTime? RefundedAt)
{
    /// <summary>A real VNPay purchase that is still Paid can be refunded.</summary>
    public bool CanRefund =>
        Status == nameof(PaymentStatus.Paid) && !IsManualGrant && Amount > 0 && !string.IsNullOrEmpty(VnpTransactionNo);

    /// <summary>A refund stuck in Refunding (crash/timeout) can be resumed with its persisted request id.</summary>
    public bool CanResumeRefund =>
        Status == nameof(PaymentStatus.Refunding) && !IsManualGrant && Amount > 0 && !string.IsNullOrEmpty(VnpTransactionNo);
}

public sealed record AdminPlanDto(
    int Id,
    string Code,
    string Audience,
    string Name,
    decimal Price,
    int JobQuota,
    int DurationDays,
    bool IsActive,
    int SortOrder,
    int PaidPaymentCount);

/// <summary>Editable plan fields. Code and audience never change.</summary>
public sealed class UpdatePlanRequest
{
    [Required, MaxLength(100)]
    public string Name { get; set; } = string.Empty;

    /// <summary>VND, whole number.</summary>
    [Range(0, 1_000_000_000)]
    public decimal Price { get; set; }

    [Range(0, 1000)]
    public int JobQuota { get; set; }

    /// <summary>Days per purchase; 0 means perpetual (free plans only).</summary>
    [Range(0, 3650)]
    public int DurationDays { get; set; }

    public bool IsActive { get; set; }

    [Range(0, 1000)]
    public int SortOrder { get; set; }
}

public sealed record AdminGrantPlanRequest(
    [Required, MaxLength(30)] string PlanCode,
    [Required, MinLength(1), MaxLength(300)] string Reason,
    [MaxLength(128)] string? IdempotencyKey = null);

public sealed record AdminGrantFeaturedRequest(
    [Range(1, 365)] int Days,
    [Required, MinLength(1), MaxLength(300)] string Reason,
    [MaxLength(128)] string? IdempotencyKey = null);

public sealed record AdminRevokeFeaturedRequest(
    [Required, MinLength(1), MaxLength(300)] string Reason);

/// <summary>Reason for revoking a manual plan or Premium grant.</summary>
public sealed record AdminRevokeRequest(
    [Required, MinLength(1), MaxLength(300)] string Reason);

/// <summary>Result of a manual grant: the zero-amount Paid payment recorded and the new expiry.</summary>
public sealed record AdminGrantResultDto(int? PaymentId, DateTime? ExpiresAt);

public sealed record AdminRefundRequest(
    [Required, MinLength(1), MaxLength(300)] string Reason);

/// <summary>
/// Result of a VNPay refund (prorated to the unused entitlement time). <paramref name="EntitlementExpiresAt"/> is the plan, feature or
/// Premium expiry after the purchased time was taken back (null when there was nothing to shorten).
/// </summary>
public sealed record AdminRefundResultDto(
    int PaymentId,
    DateTime RefundedAt,
    string? VnpRefundTransactionNo,
    DateTime? EntitlementExpiresAt);
