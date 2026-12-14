using System.ComponentModel.DataAnnotations;

namespace hotjob.Services.Billing;

/// <summary>Strongly-typed <c>Billing</c> configuration section.</summary>
public sealed class BillingOptions : IValidatableObject
{
    public const string SectionName = "Billing";

    /// <summary>Price of one featured-job boost, in VND.</summary>
    [Range(0, double.MaxValue)]
    public decimal FeaturedPrice { get; set; } = 200_000;

    /// <summary>Length of one featured-job boost, in days.</summary>
    [Range(1, 365)]
    public int FeaturedDays { get; set; } = 7;

    /// <summary>Lifetime of a VNPay checkout before it is marked expired.</summary>
    [Range(1, 120)]
    public int PaymentWindowMinutes { get; set; } = 15;

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (FeaturedPrice != decimal.Truncate(FeaturedPrice))
        {
            yield return new ValidationResult(
                "Billing:FeaturedPrice must be a whole number of VND.",
                [nameof(FeaturedPrice)]);
        }
    }
}
