using System.Net;
using hotjob.Models.Billing;
using hotjob.Services.Billing;
using Microsoft.Extensions.Options;

namespace hotjob.Tests.BillingTests;

/// <summary>VNPay URL building and callback signature rules (contract D14).</summary>
public sealed class VnPayServiceTests
{
    private const string Secret = "test-hash-secret";

    private static VnPayService Service(string secret = Secret) => new(Options.Create(new VnPayOptions
    {
        TmnCode = "TESTCODE",
        HashSecret = secret,
        BaseUrl = "https://sandbox.vnpayment.vn/paymentv2/vpcpay.html",
        ReturnUrl = "https://localhost:5001/api/vnpay/return"
    }));

    private static Payment Payment(decimal amount = 500_000) => new()
    {
        PayerUserId = "user-1",
        Purpose = PaymentPurpose.EmployerPlan,
        Amount = amount,
        VnpTxnRef = "HJ260101120000abcdef"
    };

    private static Dictionary<string, string?> ParseQuery(string url)
    {
        var query = new Uri(url).Query.TrimStart('?');
        return query.Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.Split('=', 2))
            .ToDictionary(
                part => WebUtility.UrlDecode(part[0]),
                part => (string?)WebUtility.UrlDecode(part.Length > 1 ? part[1] : string.Empty));
    }

    [Fact]
    public void CreatePaymentUrl_SignsEveryRequiredParameter_AndAmountTimes100()
    {
        var url = Service().CreatePaymentUrl(
            Payment(),
            "203.0.113.7",
            new DateTimeOffset(2026, 10, 27, 3, 4, 5, TimeSpan.Zero));

        var query = ParseQuery(url);

        Assert.Equal("2.1.0", query["vnp_Version"]);
        Assert.Equal("pay", query["vnp_Command"]);
        Assert.Equal("TESTCODE", query["vnp_TmnCode"]);
        Assert.Equal("50000000", query["vnp_Amount"]);
        Assert.Equal("VND", query["vnp_CurrCode"]);
        Assert.Equal("HJ260101120000abcdef", query["vnp_TxnRef"]);
        Assert.Equal("203.0.113.7", query["vnp_IpAddr"]);
        Assert.Equal("20261027100405", query["vnp_CreateDate"]);
        Assert.Equal("20261027101905", query["vnp_ExpireDate"]);
        Assert.Equal("vn", query["vnp_Locale"]);
        Assert.False(string.IsNullOrWhiteSpace(query["vnp_SecureHash"]));
    }

    [Theory]
    [InlineData("::1")]
    [InlineData("127.0.0.1")]
    [InlineData("::ffff:127.0.0.1")]
    public void CreatePaymentUrl_NormalizesLoopbackIpToIpv4(string clientIp)
    {
        var url = Service().CreatePaymentUrl(Payment(), clientIp, DateTimeOffset.UtcNow);

        Assert.Equal("127.0.0.1", ParseQuery(url)["vnp_IpAddr"]);
    }

    [Fact]
    public void ValidateCallback_AcceptsUrlBuiltByThisService()
    {
        var service = Service();
        var url = service.CreatePaymentUrl(Payment(), "127.0.0.1", DateTimeOffset.UtcNow);
        var query = ParseQuery(url);
        query["vnp_ResponseCode"] = "00";
        query["vnp_TransactionStatus"] = "00";
        query["vnp_SecureHash"] = VnPayService.ComputeHash(VnPayService.BuildSignedPayload(query), Secret);

        var result = service.ValidateCallback(query);

        Assert.True(result.IsValidSignature);
        Assert.Equal("HJ260101120000abcdef", result.TxnRef);
        Assert.Equal(50_000_000, result.AmountInCents);
    }

    [Fact]
    public void ValidateCallback_RejectsTamperedAmount()
    {
        var service = Service();
        var query = new Dictionary<string, string?>
        {
            ["vnp_TxnRef"] = "TX1",
            ["vnp_Amount"] = "100",
            ["vnp_ResponseCode"] = "00",
            ["vnp_TransactionStatus"] = "00"
        };
        query["vnp_SecureHash"] = VnPayService.ComputeHash(VnPayService.BuildSignedPayload(query), Secret);
        query["vnp_Amount"] = "99999999";

        Assert.False(service.ValidateCallback(query).IsValidSignature);
    }

    [Fact]
    public void ValidateCallback_RejectsMissingHashAndUnconfiguredMerchant()
    {
        var query = new Dictionary<string, string?>
        {
            ["vnp_TxnRef"] = "TX1",
            ["vnp_Amount"] = "100"
        };

        Assert.False(Service().ValidateCallback(query).IsValidSignature);

        var unconfigured = new VnPayService(Options.Create(new VnPayOptions()));
        Assert.False(unconfigured.IsConfigured);
        Assert.False(unconfigured.ValidateCallback(query).IsValidSignature);
    }

    [Fact]
    public void BuildSignedPayload_SortsByKey_AndSkipsHashAndEmptyValues()
    {
        var payload = VnPayService.BuildSignedPayload(new Dictionary<string, string?>
        {
            ["vnp_B"] = "two words",
            ["vnp_A"] = "1",
            ["vnp_SecureHash"] = "ignored",
            ["vnp_SecureHashType"] = "ignored",
            ["vnp_Empty"] = "",
            ["other"] = "ignored"
        });

        Assert.Equal("vnp_A=1&vnp_B=two+words", payload);
    }

    [Fact]
    public void ComputeHash_IsLowercaseHmacSha512()
    {
        var hash = VnPayService.ComputeHash("a=1&b=2", Secret);

        Assert.Equal(128, hash.Length);
        Assert.Equal(hash.ToLowerInvariant(), hash);
        Assert.NotEqual(VnPayService.ComputeHash("a=1&b=2", "other"), hash);
    }

    // Independently computed (Python hmac/hashlib) known-answer vectors, not via this code.
    [Fact]
    public void ComputeHash_KnownAnswerVector()
    {
        Assert.Equal(
            "eac0f3b01277c65be9e1de2c4d3de4eeefa25b9ef69c3006aa20b9415332140739a80d573c53a4191c683dfdbab0ab1c099755db72a77e3219f8f393b31d8214",
            VnPayService.ComputeHash("a=1&b=2", Secret));
        Assert.Equal(
            "c3fd8a262a14c4453107d91035333a7a5e13a4eda0758daa38367107472bd7f43edcda42581d4868889a2f47af2a80fe89c3af30bfdff1e708938e53c60bda34",
            VnPayService.ComputeHash("vnp_A=1&vnp_B=two+words", Secret));
    }

    [Fact]
    public void ValidateCallback_AcceptsExternalVector()
    {
        var query = new Dictionary<string, string?>
        {
            ["vnp_Amount"] = "50000000",
            ["vnp_ResponseCode"] = "00",
            ["vnp_TransactionStatus"] = "00",
            ["vnp_TxnRef"] = "HJ260101120000abcdef",
            ["vnp_SecureHash"] = "d66463ff972e1e541e78136dccccc86ae13bae067226ff210eb32021105e8d03602fd37fc3e5d7673735da67c4b7dc31c8c24d5cf91dd5b7ea1e1b7cbc38b896"
        };

        var result = Service().ValidateCallback(query);

        Assert.True(result.IsValidSignature);
        Assert.Equal("HJ260101120000abcdef", result.TxnRef);
        Assert.Equal(50_000_000, result.AmountInCents);
    }

    // Independently computed (Python hmac/hashlib) vector whose payload contains
    // URL-encoded characters: space -> '+', '&' -> '%26'.
    [Fact]
    public void SignedPayload_UrlEncodesSpaceAndAmpersand_KnownAnswer()
    {
        var query = new Dictionary<string, string?>
        {
            ["vnp_OrderInfo"] = "HotJob STARTER & Co",
            ["vnp_TxnRef"] = "HJ1"
        };

        var payload = VnPayService.BuildSignedPayload(query);

        Assert.Equal("vnp_OrderInfo=HotJob+STARTER+%26+Co&vnp_TxnRef=HJ1", payload);
        Assert.Equal(
            "b9b434b3b3d8e5a4e45f2877b8aeb09d602f05bf2cc51e3c4831a93122ee6428db45b7d1493d41f3bb3d36ed8b44550b21ffdc57e824c839e24cbf3306f45854",
            VnPayService.ComputeHash(payload, Secret));

        query["vnp_SecureHash"] =
            "b9b434b3b3d8e5a4e45f2877b8aeb09d602f05bf2cc51e3c4831a93122ee6428db45b7d1493d41f3bb3d36ed8b44550b21ffdc57e824c839e24cbf3306f45854";
        Assert.True(Service().ValidateCallback(query).IsValidSignature);
    }

    [Fact]
    public void CreatePaymentUrl_UsesConfiguredPaymentWindowForExpiry()
    {
        var service = new VnPayService(
            Options.Create(new VnPayOptions
            {
                TmnCode = "TESTCODE",
                HashSecret = Secret,
                BaseUrl = "https://sandbox.vnpayment.vn/paymentv2/vpcpay.html",
                ReturnUrl = "https://localhost:5001/api/vnpay/return"
            }),
            billingOptions: Options.Create(new BillingOptions { PaymentWindowMinutes = 30 }));

        var url = service.CreatePaymentUrl(
            Payment(), "203.0.113.7", new DateTimeOffset(2026, 10, 27, 3, 4, 5, TimeSpan.Zero));

        Assert.Equal("20261027103405", ParseQuery(url)["vnp_ExpireDate"]);
    }

    [Fact]
    public void BlankClientIp_ThrowsInsteadOfFallingBackToLoopback()
    {
        Assert.Throws<InvalidOperationException>(() => Service().CreatePaymentUrl(
            Payment(), "   ", DateTimeOffset.UtcNow));
    }

    [Fact]
    public void MissingReturnUrl_IsNotConfiguredAndUrlBuildingThrows()
    {
        var service = new VnPayService(Options.Create(new VnPayOptions
        {
            TmnCode = "TESTCODE",
            HashSecret = Secret,
            ReturnUrl = string.Empty
        }));

        Assert.False(service.IsConfigured);
        Assert.Throws<InvalidOperationException>(() => service.CreatePaymentUrl(
            Payment(), "203.0.113.7", DateTimeOffset.UtcNow));
    }
}
