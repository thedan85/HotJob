using hotjob.Data;
using hotjob.Models;
using hotjob.Models.Billing;
using hotjob.Models.Job;
using hotjob.Models.Users;
using hotjob.Tests.Support;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace hotjob.Tests.DataTests;

/// <summary>DB check constraints must reject rows the services would never build (SQLite EnsureCreated).</summary>
public sealed class CheckConstraintTests
{
    private static async Task<string> TableSqlAsync(TestFixture fx, string table)
    {
        await using var command = fx.Connection.CreateCommand();
        command.CommandText = "SELECT sql FROM sqlite_master WHERE type = 'table' AND name = $name";
        command.Parameters.AddWithValue("$name", table);
        return (string)(await command.ExecuteScalarAsync() ?? "");
    }

    private static async Task<(CompanyProfile Company, Plan Plan, Candidate Candidate, string PayerId)> SeedAsync(TestFixture fx)
    {
        var user = await fx.SeedUserAsync("payer@example.com", "Str0ng!Pass1", AppRoles.Candidate);
        var candidate = new Candidate { UserId = user.Id, FullName = "Cand" };
        fx.Db.Candidates.Add(candidate);
        var company = new CompanyProfile { CompanyName = "Co", Status = CompanyStatus.Approved };
        fx.Db.CompanyProfiles.Add(company);
        var plan = new Plan { Code = "STARTER", Name = "Starter", Price = 100000, DurationDays = 30 };
        fx.Db.Plans.Add(plan);
        await fx.Db.SaveChangesAsync();
        return (company, plan, candidate, user.Id);
    }

    [Fact]
    public async Task JobPosting_SalaryMinGreaterThanMax_Throws()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (company, _, _, _) = await SeedAsync(fx);

        fx.Db.JobPostings.Add(new JobPosting
        {
            CompanyProfileId = company.Id,
            Title = "T",
            Description = "D",
            SalaryMin = 3000,
            SalaryMax = 1000
        });

        await Assert.ThrowsAsync<DbUpdateException>(() => fx.Db.SaveChangesAsync());
    }

    [Theory]
    [InlineData(900, 1800)]
    public async Task JobPosting_SalaryDifferentDigitLengths_Persists(decimal salaryMin, decimal salaryMax)
    {
        // SQLite stores decimals as TEXT: '900' <= '1800' is false lexicographically.
        await using var fx = await TestFixture.CreateAsync();
        var (company, _, _, _) = await SeedAsync(fx);

        fx.Db.JobPostings.Add(new JobPosting
        {
            CompanyProfileId = company.Id,
            Title = "T",
            Description = "D",
            SalaryMin = salaryMin,
            SalaryMax = salaryMax
        });

        await fx.Db.SaveChangesAsync();
        Assert.Equal(1, await fx.Db.JobPostings.CountAsync());
    }

    [Fact]
    public async Task JobPosting_SalaryMinAboveMaxDifferentDigitLengths_Throws()
    {
        // Lexicographic TEXT comparison would wrongly accept '1800' <= '900'.
        await using var fx = await TestFixture.CreateAsync();
        var (company, _, _, _) = await SeedAsync(fx);

        fx.Db.JobPostings.Add(new JobPosting
        {
            CompanyProfileId = company.Id,
            Title = "T",
            Description = "D",
            SalaryMin = 1800,
            SalaryMax = 900
        });

        await Assert.ThrowsAsync<DbUpdateException>(() => fx.Db.SaveChangesAsync());
    }

    [Fact]
    public async Task CheckConstraints_HaveUniformPluralNames()
    {
        await using var fx = await TestFixture.CreateAsync();
        // EnsureCreated DDL carries the constraint names the consolidated migration will bake in.
        Assert.Contains("CK_JobPostings_SalaryRange", await TableSqlAsync(fx, "JobPostings"));
        Assert.Contains("CK_Payments_PurposeShape", await TableSqlAsync(fx, "Payments"));
        Assert.Contains("CK_Reviews_RatingScore", await TableSqlAsync(fx, "Reviews"));
    }

    [Fact]
    public async Task Payment_EmployerPlanWithCandidate_Throws()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (company, plan, candidate, payerId) = await SeedAsync(fx);

        fx.Db.Payments.Add(new Payment
        {
            PayerUserId = payerId,
            Purpose = PaymentPurpose.EmployerPlan,
            CompanyProfileId = company.Id,
            PlanId = plan.Id,
            CandidateId = candidate.Id,
            Amount = 100000,
            VnpTxnRef = "BADSHAPE001"
        });

        await Assert.ThrowsAsync<DbUpdateException>(() => fx.Db.SaveChangesAsync());
    }

    [Fact]
    public async Task Payment_CandidatePremiumWithoutCandidate_Throws()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (_, plan, _, payerId) = await SeedAsync(fx);

        fx.Db.Payments.Add(new Payment
        {
            PayerUserId = payerId,
            Purpose = PaymentPurpose.CandidatePremium,
            PlanId = plan.Id,
            Amount = 100000,
            VnpTxnRef = "BADSHAPE002"
        });

        await Assert.ThrowsAsync<DbUpdateException>(() => fx.Db.SaveChangesAsync());
    }

    [Fact]
    public async Task Review_RatingScoreOutOfRange_Throws()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (company, _, candidate, _) = await SeedAsync(fx);

        fx.Db.Reviews.Add(new Review
        {
            CompanyProfileId = company.Id,
            CandidateId = candidate.Id,
            RatingScore = 6
        });

        await Assert.ThrowsAsync<DbUpdateException>(() => fx.Db.SaveChangesAsync());
    }

    [Fact]
    public async Task ValidShapes_Persist()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (company, plan, candidate, payerId) = await SeedAsync(fx);
        var job = new JobPosting
        {
            CompanyProfileId = company.Id,
            Title = "T",
            Description = "D",
            SalaryMin = 1000,
            SalaryMax = 3000
        };
        fx.Db.JobPostings.Add(job);
        await fx.Db.SaveChangesAsync();

        fx.Db.Payments.Add(new Payment
        {
            PayerUserId = payerId,
            Purpose = PaymentPurpose.EmployerFeatured,
            CompanyProfileId = company.Id,
            JobPostingId = job.Id,
            Amount = 150000,
            VnpTxnRef = "GOODSHAPE001"
        });
        fx.Db.Payments.Add(new Payment
        {
            PayerUserId = payerId,
            Purpose = PaymentPurpose.CandidatePremium,
            CandidateId = candidate.Id,
            PlanId = plan.Id,
            Amount = 99000,
            VnpTxnRef = "GOODSHAPE002"
        });
        fx.Db.Reviews.Add(new Review
        {
            CompanyProfileId = company.Id,
            CandidateId = candidate.Id,
            RatingScore = 5
        });

        await fx.Db.SaveChangesAsync();
        Assert.Equal(2, await fx.Db.Payments.CountAsync());
    }
}
