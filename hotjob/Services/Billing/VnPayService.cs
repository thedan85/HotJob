using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using hotjob.Models.Billing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace hotjob.Services.Billing;

/// <summary>
/// VNPay 2.1.0 URL builder and callback verifier. The signature covers the ascending-sorted,
/// URL-encoded <c>vnp_*</c> parameters, excluding the hash itself and empty values (contract D14).
/// </summary>
public sealed class VnPayService(
    IOptions<VnPayOptions> options,
    HttpClient? httpClient = null,
    ILogger<VnPayService>? logger = null,
    IOptions<BillingOptions>? billingOptions = null) : IVnPayService
{
    private static readonly TimeSpan VietnamOffset = TimeSpan.FromHours(7);
    private static readonly string[] ExcludedKeys = ["vnp_SecureHash", "vnp_SecureHashType"];

    // Field orders for the merchant web API checksums, joined with '|' (VNPay "Truy vấn và hoàn tiền" docs).
    private static readonly string[] RefundRequestHashFields =
    [
        "vnp_RequestId", "vnp_Version", "vnp_Command", "vnp_TmnCode", "vnp_TransactionType", "vnp_TxnRef",
        "vnp_Amount", "vnp_TransactionNo", "vnp_TransactionDate", "vnp_CreateBy", "vnp_CreateDate",
        "vnp_IpAddr", "vnp_OrderInfo"
    ];

    private static readonly string[] RefundResponseHashFields =
    [
        "vnp_ResponseId", "vnp_Command", "vnp_ResponseCode", "vnp_Message", "vnp_TmnCode", "vnp_TxnRef",
        "vnp_Amount", "vnp_BankCode", "vnp_PayDate", "vnp_TransactionNo", "vnp_TransactionType",
        "vnp_TransactionStatus", "vnp_OrderInfo"
    ];

    /// <summary>VNPay asks for the calling server's IP; it is informational only.</summary>
    private const string ServerIp = "127.0.0.1";

    private VnPayOptions Options => options.Value;

    public bool IsConfigured => Options.IsConfigured;

    public string? TmnCode => Options.TmnCode;

    public string CreatePaymentUrl(Payment payment, string clientIp, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(payment);
        if (!IsConfigured)
        {
            throw new InvalidOperationException("Online payment is not configured.");
        }

        if (string.IsNullOrWhiteSpace(clientIp))
        {
            throw new InvalidOperationException("Client IP address could not be determined.");
        }

        // VNPay expects a dotted IPv4; a browser on IPv6 localhost reports ::1,
        // which the gateway rejects with a generic processing error.
        clientIp = NormalizeClientIp(clientIp);

        var createdAt = now.ToOffset(VietnamOffset);
        var windowMinutes = billingOptions?.Value.PaymentWindowMinutes is { } configured and > 0
            ? configured
            : 15;
        var expiresAt = createdAt.AddMinutes(windowMinutes);
        var parameters = new SortedDictionary<string, string?>(StringComparer.Ordinal)
        {
            ["vnp_Version"] = Options.Version,
            ["vnp_Command"] = "pay",
            ["vnp_TmnCode"] = Options.TmnCode,
            ["vnp_Locale"] = Options.Locale,
            ["vnp_CurrCode"] = "VND",
            ["vnp_TxnRef"] = payment.VnpTxnRef,
            ["vnp_OrderInfo"] = $"HotJob {payment.Purpose} {payment.VnpTxnRef}",
            ["vnp_OrderType"] = "other",
            ["vnp_Amount"] = ToCents(payment.Amount).ToString(CultureInfo.InvariantCulture),
            ["vnp_ReturnUrl"] = Options.ReturnUrl,
            ["vnp_IpAddr"] = clientIp,
            ["vnp_CreateDate"] = createdAt.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture),
            ["vnp_ExpireDate"] = expiresAt.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture)
        };

        var payload = BuildSignedPayload(parameters);
        var hash = ComputeHash(payload, Options.HashSecret);
        return $"{Options.BaseUrl}?{payload}&vnp_SecureHash={hash}";
    }

    public VnPayCallbackResult ValidateCallback(IReadOnlyDictionary<string, string?> query)
    {
        ArgumentNullException.ThrowIfNull(query);

        var providedHash = GetValue(query, "vnp_SecureHash");
        if (string.IsNullOrWhiteSpace(providedHash) || !IsConfigured)
        {
            return Parse(query, isValid: false);
        }

        var payload = BuildSignedPayload(query);
        var expectedHash = ComputeHash(payload, Options.HashSecret);
        var valid = CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(expectedHash),
            Encoding.ASCII.GetBytes(providedHash.Trim().ToLowerInvariant()));

        return Parse(query, valid);
    }

    public async Task<VnPayRefundResult> RefundAsync(
        Payment payment,
        string createdBy,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(payment);
        if (!IsConfigured)
        {
            throw new InvalidOperationException("Online payment is not configured.");
        }

        if (httpClient is null)
        {
            throw new InvalidOperationException("VnPayService was created without an HttpClient.");
        }

        var request = BuildRefundRequest(payment, createdBy, now);
        using var message = new HttpRequestMessage(HttpMethod.Post, Options.ApiUrl)
        {
            Content = new StringContent(ToJson(request), Encoding.UTF8, "application/json")
        };
        // VNPay's firewall answers 403 to requests without a User-Agent.
        message.Headers.UserAgent.ParseAdd("HotJob/1.0");
        using var response = await httpClient.SendAsync(message, cancellationToken);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        return ParseRefundResponse(body);
    }

    /// <summary>
    /// Builds the signed JSON body of a refund: type 02 for the full amount, type 03
    /// for a prorated amount supplied on <see cref="Payment.RefundAmount"/>.
    /// </summary>
    public Dictionary<string, string> BuildRefundRequest(Payment payment, string createdBy, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(payment);
        var createdBySafe = string.IsNullOrWhiteSpace(createdBy) ? "admin" : createdBy.Trim();
        var refundAmount = payment.RefundAmount ?? payment.Amount;
        var transactionType = refundAmount < payment.Amount ? "03" : "02";
        var request = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["vnp_RequestId"] = string.IsNullOrWhiteSpace(payment.VnpRefundRequestId)
                ? Guid.NewGuid().ToString("N")
                : payment.VnpRefundRequestId,
            ["vnp_Version"] = Options.Version,
            ["vnp_Command"] = "refund",
            ["vnp_TmnCode"] = Options.TmnCode,
            ["vnp_TransactionType"] = transactionType,
            ["vnp_TxnRef"] = payment.VnpTxnRef,
            ["vnp_Amount"] = ToCents(refundAmount).ToString(CultureInfo.InvariantCulture),
            ["vnp_TransactionNo"] = payment.VnpTransactionNo ?? string.Empty,
            // Must equal the vnp_CreateDate of the original pay request, which was the payment's CreatedAt.
            ["vnp_TransactionDate"] = ToVietnamTimestamp(payment.CreatedAt),
            ["vnp_CreateBy"] = createdBySafe.Length <= 245 ? createdBySafe : createdBySafe[..245],
            ["vnp_CreateDate"] = now.ToOffset(VietnamOffset).ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture),
            ["vnp_IpAddr"] = ServerIp,
            ["vnp_OrderInfo"] = $"Hoan tien {payment.VnpTxnRef}"
        };

        var data = string.Join("|", RefundRequestHashFields.Select(field => request[field]));
        request["vnp_SecureHash"] = ComputeHash(data, Options.HashSecret);
        return request;
    }

    /// <summary>Parses a refund response and checks its pipe-joined checksum.</summary>
    public VnPayRefundResult ParseRefundResponse(string body)
    {
        using var document = JsonDocument.Parse(body);
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var property in document.RootElement.EnumerateObject())
        {
            fields[property.Name] = property.Value.ValueKind switch
            {
                JsonValueKind.String => property.Value.GetString() ?? string.Empty,
                JsonValueKind.Null => string.Empty,
                _ => property.Value.GetRawText()
            };
        }

        string? Get(string key) => fields.TryGetValue(key, out var value) && value.Length > 0 ? value : null;

        var valid = false;
        if (Get("vnp_SecureHash") is { } providedHash && IsConfigured)
        {
            var data = string.Join("|", RefundResponseHashFields.Select(field => fields.GetValueOrDefault(field, string.Empty)));
            var expectedHash = ComputeHash(data, Options.HashSecret);
            valid = CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(expectedHash),
                Encoding.ASCII.GetBytes(providedHash.Trim().ToLowerInvariant()));
        }

        if (!valid)
        {
            // Keeps what is needed to diagnose a checksum mismatch; the hash itself is not logged.
            logger?.LogWarning(
                "VNPay refund response failed the signature check. Fields: {Fields}",
                string.Join(", ", fields.Where(pair => pair.Key != "vnp_SecureHash").Select(pair => $"{pair.Key}={pair.Value}")));
        }

        return new VnPayRefundResult(
            valid,
            Get("vnp_ResponseCode"),
            Get("vnp_Message"),
            Get("vnp_TransactionNo"),
            Get("vnp_TransactionStatus"));
    }

    // Written by hand so no reflection-based serializer is needed for a flat string map.
    private static string ToJson(IReadOnlyDictionary<string, string> fields)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var (key, value) in fields)
            {
                writer.WriteString(key, value);
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static string ToVietnamTimestamp(DateTime utc) =>
        new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc))
            .ToOffset(VietnamOffset)
            .ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);

    /// <summary>Builds the exact URL-encoded string that VNPay signs.</summary>
    public static string BuildSignedPayload(IReadOnlyDictionary<string, string?> parameters)
    {
        var pairs = parameters
            .Where(pair => pair.Key.StartsWith("vnp_", StringComparison.OrdinalIgnoreCase))
            .Where(pair => !ExcludedKeys.Contains(pair.Key, StringComparer.OrdinalIgnoreCase))
            .Where(pair => !string.IsNullOrEmpty(pair.Value))
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => $"{pair.Key}={WebUtility.UrlEncode(pair.Value)}");

        return string.Join("&", pairs);
    }

    /// <summary>Computes the lowercase hex HMAC-SHA512 of the signed payload.</summary>
    public static string ComputeHash(string payload, string hashSecret)
    {
        using var hmac = new HMACSHA512(Encoding.UTF8.GetBytes(hashSecret));
        return Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
    }

    private static VnPayCallbackResult Parse(IReadOnlyDictionary<string, string?> query, bool isValid) =>
        new(
            isValid,
            GetValue(query, "vnp_TxnRef"),
            GetValue(query, "vnp_ResponseCode"),
            GetValue(query, "vnp_TransactionStatus"),
            GetValue(query, "vnp_TransactionNo"),
            GetValue(query, "vnp_BankCode"),
            GetValue(query, "vnp_PayDate"),
            long.TryParse(GetValue(query, "vnp_Amount"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var cents)
                ? cents
                : 0,
            GetValue(query, "vnp_CurrCode"),
            GetValue(query, "vnp_TmnCode"));

    private static string? GetValue(IReadOnlyDictionary<string, string?> query, string key) =>
        query.TryGetValue(key, out var value) ? value : null;

    private static string NormalizeClientIp(string clientIp)
    {
        if (!IPAddress.TryParse(clientIp.Trim(), out var address))
        {
            return clientIp.Trim();
        }

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        return IPAddress.IsLoopback(address) ? "127.0.0.1" : address.ToString();
    }

    /// <summary>Converts a VND amount to the integer VNPay expects (amount × 100).</summary>
    public static long ToCents(decimal amount) => checked((long)(amount * 100m));
}
