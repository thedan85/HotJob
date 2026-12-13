using hotjob.Models.Billing;

namespace hotjob.Services.Billing;

/// <summary>Parsed and signature-checked VNPay callback parameters.</summary>
public sealed record VnPayCallbackResult(
    bool IsValidSignature,
    string? TxnRef,
    string? ResponseCode,
    string? TransactionStatus,
    string? TransactionNo,
    string? BankCode,
    string? PayDate,
    long AmountInCents,
    string? CurrCode = null,
    string? TmnCode = null);

/// <summary>
/// VNPay's answer to a refund request. <see cref="IsSuccess"/> requires response code 00 and a valid
/// response signature; anything else leaves the payment as it was.
/// </summary>
public sealed record VnPayRefundResult(
    bool IsValidSignature,
    string? ResponseCode,
    string? Message,
    string? TransactionNo,
    string? TransactionStatus)
{
    public bool IsSuccess => IsValidSignature && ResponseCode == "00";
}

/// <summary>Builds VNPay payment URLs, verifies callback signatures and requests refunds.</summary>
public interface IVnPayService
{
    /// <summary>Whether a merchant code and hash secret are configured.</summary>
    bool IsConfigured { get; }

    /// <summary>Configured merchant code, used to reject callbacks for another merchant.</summary>
    string? TmnCode => null;

    /// <summary>Builds the signed sandbox/production payment URL for a pending payment.</summary>
    string CreatePaymentUrl(Payment payment, string clientIp, DateTimeOffset now);

    /// <summary>Verifies the HMAC-SHA512 signature and parses the callback parameters.</summary>
    VnPayCallbackResult ValidateCallback(IReadOnlyDictionary<string, string?> query);

    /// <summary>
    /// Asks VNPay to refund the whole amount of a paid payment (transaction type 02).
    /// Throws <see cref="HttpRequestException"/> when VNPay cannot be reached.
    /// </summary>
    Task<VnPayRefundResult> RefundAsync(
        Payment payment,
        string createdBy,
        DateTimeOffset now,
        CancellationToken cancellationToken = default);
}
