using System.Net;
using System.Text;
using System.Text.Json;
using hotjob.Models.Billing;
using hotjob.Services.Billing;
using Microsoft.Extensions.Options;

namespace hotjob.Tests.BillingTests;

/// <summary>VNPay refund request signing and response verification (merchant web API, version 2.1.0).</summary>
public sealed class VnPayRefundTests
{
    private const string Secret = "test-hash-secret";
    private const string ApiUrl = "https://sandbox.vnpayment.vn/merchant_webapi/api/transaction";

    private static VnPayOptions Config() => new()
    {
        TmnCode = "TESTCODE",
        HashSecret = Secret,
        ApiUrl = ApiUrl,
        ReturnUrl = "https://localhost:5001/api/vnpay/return"
    };

    private static Payment PaidPayment() => new()
    {
        PayerUserId = "user-1",
        Purpose = PaymentPurpose.EmployerPlan,
        Amount = 500_000,
        Status = PaymentStatus.Paid,
        // 01:02:03 UTC is 08:02:03 in Vietnam: the vnp_CreateDate the pay request carried.
        CreatedAt = new DateTime(2026, 11, 28, 1, 2, 3, DateTimeKind.Unspecified),
        VnpTxnRef = "HJ261128010203abcdef1234",
        VnpTransactionNo = "14600001"
    };

    private static readonly DateTimeOffset Now = new(2026, 11, 29, 3, 0, 0, TimeSpan.Zero);

    private static string SignedResponse(string responseCode = "00", string secret = Secret, Action<Dictionary<string, string>>? tamper = null)
    {
        var fields = new Dictionary<string, string>
        {
            ["vnp_ResponseId"] = "resp-1",
            ["vnp_Command"] = "refund",
            ["vnp_ResponseCode"] = responseCode,
            ["vnp_Message"] = "Refund success",
            ["vnp_TmnCode"] = "TESTCODE",
            ["vnp_TxnRef"] = "HJ261128010203abcdef1234",
            ["vnp_Amount"] = "50000000",
            ["vnp_BankCode"] = "NCB",
            ["vnp_PayDate"] = "20261129100000",
            ["vnp_TransactionNo"] = "14700001",
            ["vnp_TransactionType"] = "02",
            ["vnp_TransactionStatus"] = "05",
            ["vnp_OrderInfo"] = "Hoan tien HJ261128010203abcdef1234"
        };
        var data = string.Join("|", new[]
        {
            "vnp_ResponseId", "vnp_Command", "vnp_ResponseCode", "vnp_Message", "vnp_TmnCode", "vnp_TxnRef",
            "vnp_Amount", "vnp_BankCode", "vnp_PayDate", "vnp_TransactionNo", "vnp_TransactionType",
            "vnp_TransactionStatus", "vnp_OrderInfo"
        }.Select(key => fields[key]));
        fields["vnp_SecureHash"] = VnPayService.ComputeHash(data, secret);
        tamper?.Invoke(fields);
        return JsonSerializer.Serialize(fields);
    }

    [Fact]
    public void BuildRefundRequest_FullRefund_SignsDocumentedFieldOrder()
    {
        var service = new VnPayService(Options.Create(Config()));

        var request = service.BuildRefundRequest(PaidPayment(), "admin-id", Now);

        Assert.Equal("refund", request["vnp_Command"]);
        Assert.Equal("02", request["vnp_TransactionType"]);
        Assert.Equal("50000000", request["vnp_Amount"]);
        Assert.Equal("14600001", request["vnp_TransactionNo"]);
        Assert.Equal("20261128080203", request["vnp_TransactionDate"]);
        Assert.Equal("20261129100000", request["vnp_CreateDate"]);
        Assert.Equal("admin-id", request["vnp_CreateBy"]);
        Assert.Equal(32, request["vnp_RequestId"].Length);

        var data = string.Join("|",
            request["vnp_RequestId"], "2.1.0", "refund", "TESTCODE", "02", "HJ261128010203abcdef1234", "50000000",
            "14600001", "20261128080203", "admin-id", "20261129100000", "127.0.0.1", "Hoan tien HJ261128010203abcdef1234");
        Assert.Equal(VnPayService.ComputeHash(data, Secret), request["vnp_SecureHash"]);
    }

    [Fact]
    public void BuildRefundRequest_PartialRefund_UsesPartialTransactionType()
    {
        var service = new VnPayService(Options.Create(Config()));
        var payment = PaidPayment();
        payment.RefundAmount = 200_000m;

        var request = service.BuildRefundRequest(payment, "admin-id", Now);

        Assert.Equal("03", request["vnp_TransactionType"]);
        Assert.Equal("20000000", request["vnp_Amount"]);
        var data = string.Join("|",
            request["vnp_RequestId"], "2.1.0", "refund", "TESTCODE", "03", "HJ261128010203abcdef1234", "20000000",
            "14600001", "20261128080203", "admin-id", "20261129100000", "127.0.0.1", "Hoan tien HJ261128010203abcdef1234");
        Assert.Equal(VnPayService.ComputeHash(data, Secret), request["vnp_SecureHash"]);
    }

    [Fact]
    public void BuildRefundRequest_ReusesPersistedRequestId()
    {
        var service = new VnPayService(Options.Create(Config()));
        var payment = PaidPayment();
        payment.VnpRefundRequestId = "0123456789abcdef0123456789abcdef";

        var request = service.BuildRefundRequest(payment, "admin-id", Now);

        Assert.Equal("0123456789abcdef0123456789abcdef", request["vnp_RequestId"]);
    }

    [Fact]
    public void ParseRefundResponse_VerifiesSignature()
    {
        var service = new VnPayService(Options.Create(Config()));

        var ok = service.ParseRefundResponse(SignedResponse());
        Assert.True(ok.IsSuccess);
        Assert.Equal(("14700001", "05"), (ok.TransactionNo, ok.TransactionStatus));

        var tampered = service.ParseRefundResponse(SignedResponse(tamper: f => f["vnp_Amount"] = "100"));
        Assert.False(tampered.IsValidSignature);
        Assert.False(tampered.IsSuccess);

        Assert.False(service.ParseRefundResponse(SignedResponse(secret: "wrong")).IsSuccess);
        Assert.False(service.ParseRefundResponse(SignedResponse(tamper: f => f.Remove("vnp_SecureHash"))).IsSuccess);

        var refused = service.ParseRefundResponse(SignedResponse("94"));
        Assert.True(refused.IsValidSignature);
        Assert.False(refused.IsSuccess);
        Assert.Equal("94", refused.ResponseCode);
    }

    [Fact]
    public void ParseRefundResponse_AcceptsNumericJsonValues()
    {
        var service = new VnPayService(Options.Create(Config()));
        var body = SignedResponse();
        var numeric = body.Replace("\"vnp_Amount\":\"50000000\"", "\"vnp_Amount\":50000000", StringComparison.Ordinal);

        Assert.NotEqual(body, numeric);
        Assert.True(service.ParseRefundResponse(numeric).IsSuccess);
    }

    [Fact]
    public async Task RefundAsync_PostsJsonToTheMerchantApi()
    {
        var handler = new CapturingHandler(SignedResponse());
        var service = new VnPayService(Options.Create(Config()), new HttpClient(handler));

        var result = await service.RefundAsync(PaidPayment(), "admin-id", Now);

        Assert.True(result.IsSuccess);
        Assert.Equal(HttpMethod.Post, handler.Method);
        Assert.Equal(ApiUrl, handler.Uri!.ToString());
        Assert.Equal("application/json", handler.ContentType);
        using var sent = JsonDocument.Parse(handler.Body!);
        Assert.Equal("refund", sent.RootElement.GetProperty("vnp_Command").GetString());
        Assert.Equal("HJ261128010203abcdef1234", sent.RootElement.GetProperty("vnp_TxnRef").GetString());
    }

    [Fact]
    public async Task RefundAsync_Unconfigured_Throws()
    {
        var service = new VnPayService(Options.Create(new VnPayOptions()), new HttpClient(new CapturingHandler("{}")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.RefundAsync(PaidPayment(), "admin", Now));
    }

    private sealed class CapturingHandler(string responseBody) : HttpMessageHandler
    {
        public HttpMethod? Method { get; private set; }
        public Uri? Uri { get; private set; }
        public string? ContentType { get; private set; }
        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Method = request.Method;
            Uri = request.RequestUri;
            ContentType = request.Content?.Headers.ContentType?.MediaType;
            Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseBody, Encoding.UTF8, "application/json")
            };
        }
    }
}
