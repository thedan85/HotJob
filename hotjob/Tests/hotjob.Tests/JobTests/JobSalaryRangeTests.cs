using System.ComponentModel.DataAnnotations;
using hotjob.DTOs.Job;
using hotjob.Models.Job;

namespace hotjob.Tests.JobTests;

/// <summary>Salary bounds must match the decimal(18,2) columns so out-of-range values fail validation, not the database.</summary>
public sealed class JobSalaryRangeTests
{
    [Fact]
    public void SalaryAboveColumnMaximum_FailsValidation()
    {
        var request = new CreateJobRequest
        {
            Title = "T",
            Description = "D",
            SalaryMin = 10000000000000000m,
            SalaryMax = 10000000000000000m
        };
        var results = new List<ValidationResult>();

        var valid = Validator.TryValidateObject(request, new ValidationContext(request), results, validateAllProperties: true);

        Assert.False(valid);
        Assert.Contains(results, r => r.MemberNames.Contains("SalaryMin"));
        Assert.Contains(results, r => r.MemberNames.Contains("SalaryMax"));

        var job = new JobPosting { Title = "T", Description = "D", SalaryMin = 10000000000000000m };
        var jobResults = new List<ValidationResult>();
        Assert.False(Validator.TryValidateObject(job, new ValidationContext(job), jobResults, validateAllProperties: true));
        Assert.Contains(jobResults, r => r.MemberNames.Contains("SalaryMin"));
    }

    [Fact]
    public void SalaryAtColumnMaximum_PassesValidation()
    {
        var request = new CreateJobRequest
        {
            Title = "T",
            Description = "D",
            SalaryMin = 9999999999999999.99m,
            SalaryMax = 9999999999999999.99m
        };
        var results = new List<ValidationResult>();

        Assert.True(Validator.TryValidateObject(request, new ValidationContext(request), results, validateAllProperties: true));
    }
}
