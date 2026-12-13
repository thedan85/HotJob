using hotjob.Data;
using hotjob.Models;
using hotjob.Models.Billing;
using hotjob.Models.Job;
using hotjob.Models.Users;
using hotjob.Tests.Support;
using Microsoft.EntityFrameworkCore;

namespace hotjob.Tests.DataTests;

/// <summary>DB check constraints must reject rows the services would never build (SQLite EnsureCreated).</summary>
public sealed class CheckConstraintTests
{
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
