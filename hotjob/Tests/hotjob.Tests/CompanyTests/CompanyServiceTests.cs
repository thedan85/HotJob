using hotjob.DTOs.Company;
using hotjob.Models;
using hotjob.Models.Users;
using hotjob.Repositories.Company;
using hotjob.Services.Employer;
using hotjob.Data;
using hotjob.DTOs.Employer;
using hotjob.Services.Common;
using hotjob.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace hotjob.Tests;

public sealed class CompanyServiceTests
{
    private static Services.Company.CompanyService CreateService(TestFixture fx) =>
        new(new CompanyRepository(fx.Db), fx.Db, TimeProvider.System,
            NullLogger<Services.Company.CompanyService>.Instance);

    private static async Task<Candidate> SeedCandidateAsync(TestFixture fx, string email, string name)
    {
        var user = await fx.SeedUserAsync(email, "Str0ng!Pass1", AppRoles.Candidate);
        var candidate = new Candidate { UserId = user.Id, FullName = name };
        fx.Db.Candidates.Add(candidate);
        await fx.Db.SaveChangesAsync();
        return candidate;
    }

    private static async Task SeedCompanyAsync(
        TestFixture fx,
        string name,
        CompanyStatus status = CompanyStatus.Approved,
        string? industry = null,
        string? location = null)
    {
        fx.Db.CompanyProfiles.Add(new CompanyProfile
        {
            CompanyName = name,
            Status = status,
            Industry = industry,
            Location = location
        });
        await fx.Db.SaveChangesAsync();
    }

    [Fact]
    public async Task ListAndDetail_IncludeAverageRating()
    {
        await using var fx = await TestFixture.CreateAsync();
        await SeedCompanyAsync(fx, "Rated Co");
        var company = await fx.Db.CompanyProfiles.AsNoTracking().SingleAsync(c => c.CompanyName == "Rated Co");
        var first = await SeedCandidateAsync(fx, "first@example.com", "First");
        var second = await SeedCandidateAsync(fx, "second@example.com", "Second");
        fx.Db.Reviews.AddRange(
            new Review { CompanyProfileId = company.Id, CandidateId = first.Id, RatingScore = 5 },
            new Review { CompanyProfileId = company.Id, CandidateId = second.Id, RatingScore = 4 });
        await fx.Db.SaveChangesAsync();

        var list = await CreateService(fx).ListAsync(new CompanyListQuery());
        var detail = await CreateService(fx).GetDetailAsync(company.Id);

        var item = Assert.Single(list.Data!.Items);
        Assert.Equal(4.5, item.AverageRating);
        Assert.Equal(2, item.ReviewCount);
        Assert.Equal(4.5, detail.Data!.AverageRating);
        Assert.Equal(2, detail.Data.ReviewCount);
    }

    [Fact]
    public async Task List_OnlyApproved_Returned()
    {
        await using var fx = await TestFixture.CreateAsync();
        await SeedCompanyAsync(fx, "Approved Co");
        await SeedCompanyAsync(fx, "Pending Co", CompanyStatus.Pending);
        await SeedCompanyAsync(fx, "Rejected Co", CompanyStatus.Rejected);

        var result = await CreateService(fx).ListAsync(new CompanyListQuery());

        Assert.True(result.Success);
        var names = result.Data!.Items.Select(c => c.CompanyName).ToList();
        Assert.Contains("Approved Co", names);
        Assert.DoesNotContain("Pending Co", names);
        Assert.DoesNotContain("Rejected Co", names);
    }

    [Fact]
    public async Task List_Search_MatchesNameOnly()
    {
        await using var fx = await TestFixture.CreateAsync();
        await SeedCompanyAsync(fx, "Acme Software", industry: "Finance");
        await SeedCompanyAsync(fx, "Other Corp", industry: "Acme Software");

        var result = await CreateService(fx).ListAsync(new CompanyListQuery { Search = "acme" });

        Assert.True(result.Success);
        Assert.Single(result.Data!.Items);
        Assert.Equal("Acme Software", result.Data.Items[0].CompanyName);
    }

    [Fact]
    public async Task List_Search_CaseInsensitive()
    {
        await using var fx = await TestFixture.CreateAsync();
        await SeedCompanyAsync(fx, "Software House");

        var result = await CreateService(fx).ListAsync(new CompanyListQuery { Search = "SOFTWARE" });

        Assert.True(result.Success);
        Assert.Single(result.Data!.Items);
    }

    [Fact]
    public async Task List_Search_TreatsWildcardsLiterally()
    {
        await using var fx = await TestFixture.CreateAsync();
        await SeedCompanyAsync(fx, "100% Remote Co");
        await SeedCompanyAsync(fx, "100X Remote Co");
        await SeedCompanyAsync(fx, "Under_score Co");
        await SeedCompanyAsync(fx, "UnderXscore Co");

        var percent = await CreateService(fx).ListAsync(new CompanyListQuery { Search = "100%" });
        var underscore = await CreateService(fx).ListAsync(new CompanyListQuery { Search = "Under_" });

        Assert.Equal(["100% Remote Co"], percent.Data!.Items.Select(company => company.CompanyName).ToArray());
        Assert.Equal(["Under_score Co"], underscore.Data!.Items.Select(company => company.CompanyName).ToArray());
    }

    [Fact]
    public async Task List_IndustryFilter_MultiSelect()
    {
        await using var fx = await TestFixture.CreateAsync();
        await SeedCompanyAsync(fx, "A", industry: "Software");
        await SeedCompanyAsync(fx, "B", industry: "Finance");
        await SeedCompanyAsync(fx, "C", industry: "Health");

        var result = await CreateService(fx).ListAsync(new CompanyListQuery
        {
            Industries = ["Software", "Finance"]
        });

        Assert.True(result.Success);
        Assert.Equal(2, result.Data!.Items.Count);
    }

    [Fact]
    public async Task List_Filter_CaseInsensitive_And_Whitespace()
    {
        await using var fx = await TestFixture.CreateAsync();
        await SeedCompanyAsync(fx, "A", industry: "Software", location: "Hanoi");

        var result = await CreateService(fx).ListAsync(new CompanyListQuery
        {
            Industries = [" software "],
            Locations = ["HANOI"]
        });

        Assert.True(result.Success);
        Assert.Single(result.Data!.Items);
    }

    [Fact]
    public async Task List_LocationAndIndustry_Combined()
    {
        await using var fx = await TestFixture.CreateAsync();
        await SeedCompanyAsync(fx, "Match", industry: "Software", location: "Hanoi");
        await SeedCompanyAsync(fx, "WrongCity", industry: "Software", location: "Saigon");
        await SeedCompanyAsync(fx, "WrongIndustry", industry: "Finance", location: "Hanoi");

        var result = await CreateService(fx).ListAsync(new CompanyListQuery
        {
            Industries = ["Software"],
            Locations = ["Hanoi"]
        });

        Assert.True(result.Success);
        Assert.Single(result.Data!.Items);
        Assert.Equal("Match", result.Data.Items[0].CompanyName);
    }

    [Fact]
    public async Task List_Paging_FixedPageSize20()
    {
        await using var fx = await TestFixture.CreateAsync();
        for (var i = 0; i < 21; i++)
            await SeedCompanyAsync(fx, $"Company {i:00}");

        var service = CreateService(fx);
        var page1 = await service.ListAsync(new CompanyListQuery { Page = 1 });
        var page2 = await service.ListAsync(new CompanyListQuery { Page = 2 });

        Assert.True(page1.Success);
        Assert.Equal(20, page1.Data!.Items.Count);
        Assert.Equal(20, page1.Data.PageSize);
        Assert.Equal(21, page1.Data.TotalCount);
        Assert.Equal(2, page1.Data.TotalPages);
        Assert.True(page2.Success);
        Assert.Single(page2.Data!.Items);
    }

    [Fact]
    public async Task List_EmptyFilters_NoConstraint()
    {
        await using var fx = await TestFixture.CreateAsync();
        await SeedCompanyAsync(fx, "A", industry: "Software", location: "Hanoi");
        await SeedCompanyAsync(fx, "B", industry: "Finance", location: "Saigon");

        var result = await CreateService(fx).ListAsync(new CompanyListQuery
        {
            Industries = [],
            Locations = ["  "]
        });

        Assert.True(result.Success);
        Assert.Equal(2, result.Data!.Items.Count);
    }

    [Fact]
    public async Task FilterOptions_DistinctApprovedOnly()
    {
        await using var fx = await TestFixture.CreateAsync();
        await SeedCompanyAsync(fx, "A", industry: "Software", location: "Hanoi");
        await SeedCompanyAsync(fx, "B", industry: "Software", location: "Saigon");
        await SeedCompanyAsync(fx, "Pending", CompanyStatus.Pending, "PendingIndustry", "PendingCity");
        await SeedCompanyAsync(fx, "Blank", industry: "  ", location: "");

        var result = await CreateService(fx).GetFilterOptionsAsync();

        Assert.True(result.Success);
        Assert.Equal(["Software"], result.Data!.Industries);
        Assert.Equal(["Hanoi", "Saigon"], result.Data.Locations);
    }

    [Fact]
    public async Task FilterOptions_Whitespace_Deduped()
    {
        await using var fx = await TestFixture.CreateAsync();
        await SeedCompanyAsync(fx, "A", industry: "Hanoisoft", location: "Hanoi");
        await SeedCompanyAsync(fx, "B", industry: "Hanoisoft", location: " Hanoi ");

        var result = await CreateService(fx).GetFilterOptionsAsync();

        Assert.True(result.Success);
        Assert.Equal(["Hanoi"], result.Data!.Locations);
    }

    [Fact]
    public async Task GetDetail_Approved_ReturnsDetail()
    {
        await using var fx = await TestFixture.CreateAsync();
        fx.Db.CompanyProfiles.Add(new CompanyProfile
        {
            CompanyName = "Acme",
            Status = CompanyStatus.Approved,
            Industry = "Software",
            Location = "Hanoi",
            Scale = CompanyScale.From10To49,
            Website = "https://acme.example.com",
            Description = "We build things."
        });
        await fx.Db.SaveChangesAsync();
        var id = fx.Db.CompanyProfiles.Single().Id;

        var result = await CreateService(fx).GetDetailAsync(id);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal("Acme", result.Data!.CompanyName);
        Assert.Equal("Software", result.Data.Industry);
        Assert.Equal(CompanyScale.From10To49, result.Data.Scale);
        Assert.Equal("https://acme.example.com", result.Data.Website);
    }

    [Fact]
    public async Task GetDetail_NonApprovedOrMissing_ReturnsNotFound()
    {
        await using var fx = await TestFixture.CreateAsync();
        await SeedCompanyAsync(fx, "Pending Co", CompanyStatus.Pending);
        await SeedCompanyAsync(fx, "Rejected Co", CompanyStatus.Rejected);
        var pendingId = fx.Db.CompanyProfiles.Single(c => c.Status == CompanyStatus.Pending).Id;
        var rejectedId = fx.Db.CompanyProfiles.Single(c => c.Status == CompanyStatus.Rejected).Id;
        var service = CreateService(fx);

        var pending = await service.GetDetailAsync(pendingId);
        var rejected = await service.GetDetailAsync(rejectedId);
        var missing = await service.GetDetailAsync(9999);
        var zero = await service.GetDetailAsync(0);

        Assert.Equal(ServiceErrorType.NotFound, pending.ErrorType);
        Assert.Equal(ServiceErrorType.NotFound, rejected.ErrorType);
        Assert.Equal(ServiceErrorType.NotFound, missing.ErrorType);
        Assert.Equal(ServiceErrorType.NotFound, zero.ErrorType);
    }

    [Fact]
    public async Task GetDetail_Approved_ReturnsOwnerName()
    {
        await using var fx = await TestFixture.CreateAsync();
        var company = new CompanyProfile { CompanyName = "Acme", Status = CompanyStatus.Approved };
        fx.Db.CompanyProfiles.Add(company);
        await fx.Db.SaveChangesAsync();
        var owner = await fx.SeedUserAsync("owner@example.com", "Str0ng!Pass1", AppRoles.Employer);
        fx.Db.Employers.Add(new Employer
        {
            UserId = owner.Id,
            CompanyProfileId = company.Id,
            FullName = "Acme HR",
            IsOwner = true,
            MembershipStatus = MembershipStatus.Active
        });
        await fx.Db.SaveChangesAsync();

        var result = await CreateService(fx).GetDetailAsync(company.Id);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal("Acme HR", result.Data!.OwnerName);
    }

    [Fact]
    public async Task GetReviews_Paged_OrderedNewestFirst()
    {
        await using var fx = await TestFixture.CreateAsync();
        var company = new CompanyProfile { CompanyName = "Acme", Status = CompanyStatus.Approved };
        fx.Db.CompanyProfiles.Add(company);
        await fx.Db.SaveChangesAsync();
        var first = await SeedCandidateAsync(fx, "c1@example.com", "Cand One");
        var second = await SeedCandidateAsync(fx, "c2@example.com", "Cand Two");
        fx.Db.Reviews.Add(new Review
        {
            CompanyProfileId = company.Id,
            CandidateId = first.Id,
            RatingScore = 5,
            ReviewText = "Great",
            CreatedAt = DateTime.UtcNow.AddDays(-1)
        });
        fx.Db.Reviews.Add(new Review
        {
            CompanyProfileId = company.Id,
            CandidateId = second.Id,
            RatingScore = 3,
            ReviewText = "Okay",
            CreatedAt = DateTime.UtcNow
        });
        await fx.Db.SaveChangesAsync();

        var result = await CreateService(fx).GetReviewsAsync(company.Id, page: 1);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal(2, result.Data!.TotalCount);
        Assert.Equal("Okay", result.Data.Items[0].ReviewText);
        Assert.Equal("Cand Two", result.Data.Items[0].ReviewerName);
        Assert.Equal(3, result.Data.Items[0].RatingScore);
    }

    [Fact]
    public async Task GetReviews_UnknownCompany_Empty()
    {
        await using var fx = await TestFixture.CreateAsync();

        var result = await CreateService(fx).GetReviewsAsync(9999, page: 1);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Empty(result.Data!.Items);
        Assert.Equal(0, result.Data.TotalCount);
    }

    [Fact]
    public async Task Detail_RoundsAverageAwayFromZero()
    {
        await using var fx = await TestFixture.CreateAsync();
        await SeedCompanyAsync(fx, "Rounding Co");
        var company = fx.Db.CompanyProfiles.AsNoTracking().Single(c => c.CompanyName == "Rounding Co");
        // 5,4,4,4 averages 4.25: away-from-zero at 1dp is 4.3 (banker's would give 4.2).
        for (var i = 0; i < 4; i++)
        {
            var candidate = await SeedCandidateAsync(fx, $"round{i}@example.com", $"R {i}");
            fx.Db.Reviews.Add(new Review { CompanyProfileId = company.Id, CandidateId = candidate.Id, RatingScore = i == 0 ? 5 : 4 });
        }

        await fx.Db.SaveChangesAsync();

        var detail = await CreateService(fx).GetDetailAsync(company.Id);

        Assert.True(detail.Success);
        Assert.Equal(4.3, detail.Data!.AverageRating);
    }
}

public sealed class EmployerCompanyServiceTests
{
    private static global::hotjob.Services.Employer.CompanyService CreateService(TestFixture fx) =>
        new(fx.Db, NullLogger<global::hotjob.Services.Employer.CompanyService>.Instance, TimeProvider.System);

    private static async Task<(string OwnerId, int CompanyId, string OwnerUserId)> SeedCompanyAsync(
        TestFixture fx, string email, int? pendingCount = 0)
    {
        var owner = await fx.SeedUserAsync(email, "Str0ng!Pass1", AppRoles.Employer);
        var company = new CompanyProfile { CompanyName = $"Co {email}", Status = CompanyStatus.Approved };
        fx.Db.CompanyProfiles.Add(company);
        await fx.Db.SaveChangesAsync();
        var ownerRow = new Employer
        {
            UserId = owner.Id,
            CompanyProfileId = company.Id,
            FullName = "Owner",
            IsOwner = true,
            MembershipStatus = MembershipStatus.Active
        };
        fx.Db.Employers.Add(ownerRow);
        for (var i = 0; i < pendingCount; i++)
        {
            var pending = await fx.SeedUserAsync($"pending{i}-{email}", "Str0ng!Pass1", AppRoles.Employer);
            fx.Db.Employers.Add(new Employer
            {
                UserId = pending.Id,
                CompanyProfileId = company.Id,
                FullName = $"Pending {i}",
                MembershipStatus = MembershipStatus.Pending
            });
        }

        await fx.Db.SaveChangesAsync();
        return (owner.Id, company.Id, owner.Id);
    }

    [Fact]
    public async Task GetPage_Owner_ReturnsCompanyMembersAndOwnerFlag()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (ownerId, _, _) = await SeedCompanyAsync(fx, "owner@example.com", pendingCount: 1);
        var svc = new global::hotjob.Services.Employer.CompanyService(fx.Db, NullLogger<global::hotjob.Services.Employer.CompanyService>.Instance, TimeProvider.System);

        var result = await svc.GetPageAsync(ownerId);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.True(result.Data!.IsOwner);
        Assert.Equal(2, result.Data.Members.Count);
        Assert.True(result.Data.Members[0].IsOwner);
    }

    [Fact]
    public async Task GetPage_PendingMember_BlockedUnauthorized()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (_, _, _) = await SeedCompanyAsync(fx, "owner@example.com", pendingCount: 1);
        var pending = await fx.SeedUserAsync("late@example.com", "Str0ng!Pass1", AppRoles.Employer);
        var companyId = fx.Db.CompanyProfiles.First().Id;
        fx.Db.Employers.Add(new Employer
        {
            UserId = pending.Id,
            CompanyProfileId = companyId,
            FullName = "Late",
            MembershipStatus = MembershipStatus.Pending
        });
        await fx.Db.SaveChangesAsync();
        var svc = new global::hotjob.Services.Employer.CompanyService(fx.Db, NullLogger<global::hotjob.Services.Employer.CompanyService>.Instance, TimeProvider.System);

        var result = await svc.GetPageAsync(pending.Id);

        Assert.False(result.Success);
        Assert.Equal(ServiceErrorType.Unauthorized, result.ErrorType);
    }

    [Fact]
    public async Task Update_Owner_UpdatesFields()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (ownerId, _, _) = await SeedCompanyAsync(fx, "owner@example.com");
        var svc = new global::hotjob.Services.Employer.CompanyService(fx.Db, NullLogger<global::hotjob.Services.Employer.CompanyService>.Instance, TimeProvider.System);

        var result = await svc.UpdateAsync(ownerId, new UpdateCompanyRequest
        {
            Website = "https://co.example.com",
            Industry = "Retail",
            Location = "HCMC",
            Scale = CompanyScale.From10To49,
            Description = "Hiring."
        });

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal("https://co.example.com", result.Data!.Website);
        Assert.Equal(CompanyScale.From10To49, result.Data.Scale);
    }

    [Fact]
    public async Task Update_EmptyWebsite_ClearsExistingWebsite()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (ownerId, _, _) = await SeedCompanyAsync(fx, "owner@example.com");
        var svc = new global::hotjob.Services.Employer.CompanyService(fx.Db, NullLogger<global::hotjob.Services.Employer.CompanyService>.Instance, TimeProvider.System);

        var set = await svc.UpdateAsync(ownerId, new UpdateCompanyRequest { Website = "https://co.example.com" });
        Assert.True(set.Success, string.Join("; ", set.Errors));
        Assert.Equal("https://co.example.com", set.Data!.Website);

        var cleared = await svc.UpdateAsync(ownerId, new UpdateCompanyRequest { Website = "" });
        Assert.True(cleared.Success, string.Join("; ", cleared.Errors));
        Assert.Null(cleared.Data!.Website);
        Assert.Null(fx.Db.CompanyProfiles.First().Website);

        var whitespace = await svc.UpdateAsync(ownerId, new UpdateCompanyRequest { Website = "https://again.example.com" });
        Assert.True(whitespace.Success, string.Join("; ", whitespace.Errors));
        var clearedAgain = await svc.UpdateAsync(ownerId, new UpdateCompanyRequest { Website = "   " });
        Assert.True(clearedAgain.Success, string.Join("; ", clearedAgain.Errors));
        Assert.Null(clearedAgain.Data!.Website);
    }

    [Fact]
    public async Task Update_InvalidWebsite_Rejected_ValidWebsiteAccepted()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (ownerId, _, _) = await SeedCompanyAsync(fx, "owner@example.com");
        var svc = new global::hotjob.Services.Employer.CompanyService(fx.Db, NullLogger<global::hotjob.Services.Employer.CompanyService>.Instance, TimeProvider.System);

        var invalid = await svc.UpdateAsync(ownerId, new UpdateCompanyRequest { Website = "not a url" });
        Assert.False(invalid.Success);
        Assert.Equal(ServiceErrorType.Validation, invalid.ErrorType);
        Assert.Null(fx.Db.CompanyProfiles.First().Website);

        var valid = await svc.UpdateAsync(ownerId, new UpdateCompanyRequest { Website = "https://co.example.com/path?q=1" });
        Assert.True(valid.Success, string.Join("; ", valid.Errors));
        Assert.Equal("https://co.example.com/path?q=1", valid.Data!.Website);
    }

    [Fact]
    public async Task Update_NonOwner_Blocked()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (_, _, _) = await SeedCompanyAsync(fx, "owner@example.com");
        var member = await fx.SeedUserAsync("member@example.com", "Str0ng!Pass1", AppRoles.Employer);
        var companyId = fx.Db.CompanyProfiles.First().Id;
        fx.Db.Employers.Add(new Employer
        {
            UserId = member.Id,
            CompanyProfileId = companyId,
            FullName = "Member",
            MembershipStatus = MembershipStatus.Active
        });
        await fx.Db.SaveChangesAsync();
        var svc = new global::hotjob.Services.Employer.CompanyService(fx.Db, NullLogger<global::hotjob.Services.Employer.CompanyService>.Instance, TimeProvider.System);

        var result = await svc.UpdateAsync(member.Id, new UpdateCompanyRequest { Industry = "X" });

        Assert.False(result.Success);
        Assert.Equal(ServiceErrorType.Unauthorized, result.ErrorType);
    }

    [Fact]
    public async Task Approve_Pending_Activates()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (ownerId, _, _) = await SeedCompanyAsync(fx, "owner@example.com", pendingCount: 1);
        var pendingId = fx.Db.Employers.Where(e => !e.IsOwner).Select(e => e.Id).First();
        var svc = new global::hotjob.Services.Employer.CompanyService(fx.Db, NullLogger<global::hotjob.Services.Employer.CompanyService>.Instance, TimeProvider.System);

        var result = await svc.ApproveMemberAsync(ownerId, pendingId);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal(MembershipStatus.Active, result.Data!.MembershipStatus);
    }

    [Fact]
    public async Task Reject_Pending_Rejects()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (ownerId, _, _) = await SeedCompanyAsync(fx, "owner@example.com", pendingCount: 1);
        var pendingId = fx.Db.Employers.Where(e => !e.IsOwner).Select(e => e.Id).First();
        var svc = new global::hotjob.Services.Employer.CompanyService(fx.Db, NullLogger<global::hotjob.Services.Employer.CompanyService>.Instance, TimeProvider.System);

        var result = await svc.RejectMemberAsync(ownerId, pendingId);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal(MembershipStatus.Rejected, result.Data!.MembershipStatus);
    }

    [Fact]
    public async Task Remove_ActiveMember_RemovesAccessAndNotifies()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (ownerId, _, _) = await SeedCompanyAsync(fx, "owner@example.com");
        var memberUser = await fx.SeedUserAsync("member@example.com", "Str0ng!Pass1", AppRoles.Employer);
        var companyId = fx.Db.CompanyProfiles.First().Id;
        var member = new Employer
        {
            UserId = memberUser.Id,
            CompanyProfileId = companyId,
            FullName = "Member",
            MembershipStatus = MembershipStatus.Active
        };
        fx.Db.Employers.Add(member);
        await fx.Db.SaveChangesAsync();
        var svc = new global::hotjob.Services.Employer.CompanyService(fx.Db, NullLogger<global::hotjob.Services.Employer.CompanyService>.Instance, TimeProvider.System);

        var result = await svc.RemoveMemberAsync(ownerId, member.Id);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal(MembershipStatus.Rejected, result.Data!.MembershipStatus);
        var stored = await fx.Db.Employers.AsNoTracking().SingleAsync(e => e.Id == member.Id);
        Assert.Equal(MembershipStatus.Rejected, stored.MembershipStatus);
        Assert.False(stored.IsActive);
        var note = await fx.Db.Notifications.AsNoTracking().SingleAsync(n => n.UserId == memberUser.Id);
        Assert.Equal(NotificationKinds.MembershipRejected, note.Kind);
        Assert.Contains("removed", note.Title);
        Assert.False((await svc.GetPageAsync(memberUser.Id)).Success);
    }

    [Fact]
    public async Task Remove_Owner_ReturnsConflict()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (ownerId, _, _) = await SeedCompanyAsync(fx, "owner@example.com");
        var ownerRowId = fx.Db.Employers.Where(e => e.IsOwner).Select(e => e.Id).First();
        var svc = new global::hotjob.Services.Employer.CompanyService(fx.Db, NullLogger<global::hotjob.Services.Employer.CompanyService>.Instance, TimeProvider.System);

        var result = await svc.RemoveMemberAsync(ownerId, ownerRowId);

        Assert.False(result.Success);
        Assert.Equal(ServiceErrorType.Conflict, result.ErrorType);
    }

    [Fact]
    public async Task Remove_ByNonOwner_ReturnsUnauthorized()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (_, _, _) = await SeedCompanyAsync(fx, "owner@example.com");
        var member = await fx.SeedUserAsync("member@example.com", "Str0ng!Pass1", AppRoles.Employer);
        var other = await fx.SeedUserAsync("other@example.com", "Str0ng!Pass1", AppRoles.Employer);
        var companyId = fx.Db.CompanyProfiles.First().Id;
        fx.Db.Employers.Add(new Employer
        {
            UserId = member.Id, CompanyProfileId = companyId, FullName = "Member", MembershipStatus = MembershipStatus.Active
        });
        var otherRow = new Employer
        {
            UserId = other.Id, CompanyProfileId = companyId, FullName = "Other", MembershipStatus = MembershipStatus.Active
        };
        fx.Db.Employers.Add(otherRow);
        await fx.Db.SaveChangesAsync();
        var svc = new global::hotjob.Services.Employer.CompanyService(fx.Db, NullLogger<global::hotjob.Services.Employer.CompanyService>.Instance, TimeProvider.System);

        var result = await svc.RemoveMemberAsync(member.Id, otherRow.Id);

        Assert.False(result.Success);
        Assert.Equal(ServiceErrorType.Unauthorized, result.ErrorType);
    }

    [Fact]
    public async Task TransferOwnership_SwapsOwnerFlagsAndNotifies()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (ownerId, _, _) = await SeedCompanyAsync(fx, "owner@example.com");
        var memberUser = await fx.SeedUserAsync("member@example.com", "Str0ng!Pass1", AppRoles.Employer);
        var companyId = fx.Db.CompanyProfiles.First().Id;
        var member = new Employer
        {
            UserId = memberUser.Id,
            CompanyProfileId = companyId,
            FullName = "Member",
            MembershipStatus = MembershipStatus.Active
        };
        fx.Db.Employers.Add(member);
        await fx.Db.SaveChangesAsync();
        var svc = new global::hotjob.Services.Employer.CompanyService(fx.Db, NullLogger<global::hotjob.Services.Employer.CompanyService>.Instance, TimeProvider.System);

        var result = await svc.TransferOwnershipAsync(ownerId, member.Id);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.True(result.Data!.IsOwner);
        var storedMember = await fx.Db.Employers.AsNoTracking().SingleAsync(e => e.Id == member.Id);
        Assert.True(storedMember.IsOwner);
        var storedOwner = await fx.Db.Employers.AsNoTracking().SingleAsync(e => e.UserId == ownerId);
        Assert.False(storedOwner.IsOwner);
        var note = await fx.Db.Notifications.AsNoTracking().SingleAsync(n => n.UserId == memberUser.Id);
        Assert.Equal(NotificationKinds.MembershipTransferred, note.Kind);
        Assert.Contains("Ownership", note.Title);
        Assert.True((await svc.GetPageAsync(memberUser.Id)).Data!.IsOwner);
        Assert.False((await svc.GetPageAsync(ownerId)).Data!.IsOwner);
    }

    [Fact]
    public async Task TransferOwnership_ToPendingMember_ReturnsConflict()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (ownerId, _, _) = await SeedCompanyAsync(fx, "owner@example.com", pendingCount: 1);
        var pendingId = fx.Db.Employers.Where(e => !e.IsOwner).Select(e => e.Id).First();
        var svc = new global::hotjob.Services.Employer.CompanyService(fx.Db, NullLogger<global::hotjob.Services.Employer.CompanyService>.Instance, TimeProvider.System);

        var result = await svc.TransferOwnershipAsync(ownerId, pendingId);

        Assert.False(result.Success);
        Assert.Equal(ServiceErrorType.Conflict, result.ErrorType);
    }

    [Fact]
    public async Task Approve_ActiveMember_ReturnsConflict()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (ownerId, _, _) = await SeedCompanyAsync(fx, "owner@example.com");
        var ownerRowId = fx.Db.Employers.Where(e => e.IsOwner).Select(e => e.Id).First();
        var svc = new global::hotjob.Services.Employer.CompanyService(fx.Db, NullLogger<global::hotjob.Services.Employer.CompanyService>.Instance, TimeProvider.System);

        var result = await svc.ApproveMemberAsync(ownerId, ownerRowId);

        Assert.False(result.Success);
        Assert.Equal(ServiceErrorType.Conflict, result.ErrorType);
    }

    [Fact]
    public async Task Transition_ForeignCompanyMember_ReturnsNotFound()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (ownerId, _, _) = await SeedCompanyAsync(fx, "owner@example.com");
        var other = await fx.SeedUserAsync("other@example.com", "Str0ng!Pass1", AppRoles.Employer);
        var otherCompany = new CompanyProfile { CompanyName = "Other", Status = CompanyStatus.Approved };
        fx.Db.CompanyProfiles.Add(otherCompany);
        await fx.Db.SaveChangesAsync();
        var foreign = new Employer
        {
            UserId = other.Id,
            CompanyProfileId = otherCompany.Id,
            FullName = "Foreign",
            MembershipStatus = MembershipStatus.Pending
        };
        fx.Db.Employers.Add(foreign);
        await fx.Db.SaveChangesAsync();
        var svc = new global::hotjob.Services.Employer.CompanyService(fx.Db, NullLogger<global::hotjob.Services.Employer.CompanyService>.Instance, TimeProvider.System);

        var result = await svc.ApproveMemberAsync(ownerId, foreign.Id);

        Assert.False(result.Success);
        Assert.Equal(ServiceErrorType.NotFound, result.ErrorType);
    }

    [Fact]
    public async Task GetPage_SuspendedEmployer_ReturnsUnauthorized()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (ownerId, _, _) = await SeedCompanyAsync(fx, "owner@example.com");
        fx.Db.Employers.Single(e => e.UserId == ownerId).IsActive = false;
        await fx.Db.SaveChangesAsync();
        fx.Db.ChangeTracker.Clear();

        var result = await CreateService(fx).GetPageAsync(ownerId);

        Assert.False(result.Success);
        Assert.Equal(ServiceErrorType.Unauthorized, result.ErrorType);
    }

    [Fact]
    public async Task GetPage_DeactivatedCompany_ReturnsUnauthorized()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (ownerId, _, _) = await SeedCompanyAsync(fx, "owner@example.com");
        fx.Db.CompanyProfiles.Single().IsActive = false;
        await fx.Db.SaveChangesAsync();
        fx.Db.ChangeTracker.Clear();

        var result = await CreateService(fx).GetPageAsync(ownerId);

        Assert.False(result.Success);
        Assert.Equal(ServiceErrorType.Unauthorized, result.ErrorType);
    }

    [Fact]
    public async Task GetPage_HidesRejectedRowsAndPendingRowsForNonOwner()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (ownerId, companyId, _) = await SeedCompanyAsync(fx, "owner@example.com", pendingCount: 1);
        var memberUser = await fx.SeedUserAsync("member@example.com", "Str0ng!Pass1", AppRoles.Employer);
        fx.Db.Employers.Add(new Employer { UserId = memberUser.Id, CompanyProfileId = companyId, FullName = "Member", MembershipStatus = MembershipStatus.Active });
        var rejectedUser = await fx.SeedUserAsync("rejected@example.com", "Str0ng!Pass1", AppRoles.Employer);
        fx.Db.Employers.Add(new Employer { UserId = rejectedUser.Id, CompanyProfileId = companyId, FullName = "Rejected", MembershipStatus = MembershipStatus.Rejected });
        await fx.Db.SaveChangesAsync();
        fx.Db.ChangeTracker.Clear();
        var svc = CreateService(fx);

        var ownerPage = await svc.GetPageAsync(ownerId);
        Assert.True(ownerPage.Success, string.Join("; ", ownerPage.Errors));
        Assert.DoesNotContain(ownerPage.Data!.Members, m => m.Email == "rejected@example.com");
        Assert.Contains(ownerPage.Data.Members, m => m.Email == "pending0-owner@example.com");

        var memberPage = await svc.GetPageAsync(memberUser.Id);
        Assert.True(memberPage.Success, string.Join("; ", memberPage.Errors));
        Assert.DoesNotContain(memberPage.Data!.Members, m => m.MembershipStatus == MembershipStatus.Pending);
        Assert.DoesNotContain(memberPage.Data.Members, m => m.Email == "pending0-owner@example.com");
        Assert.DoesNotContain(memberPage.Data.Members, m => m.Email == "rejected@example.com");
    }

    [Fact]
    public async Task Update_ApprovedCompany_ChangedFieldReturnsToPending()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (ownerId, _, _) = await SeedCompanyAsync(fx, "owner@example.com");
        var svc = CreateService(fx);

        var unchanged = await svc.UpdateAsync(ownerId, new UpdateCompanyRequest());
        Assert.True(unchanged.Success, string.Join("; ", unchanged.Errors));
        Assert.Equal(CompanyStatus.Approved, unchanged.Data!.Status);

        var changed = await svc.UpdateAsync(ownerId, new UpdateCompanyRequest { Description = "New description." });
        Assert.True(changed.Success, string.Join("; ", changed.Errors));
        Assert.Equal(CompanyStatus.Pending, changed.Data!.Status);
        Assert.Equal(CompanyStatus.Pending, fx.Db.CompanyProfiles.AsNoTracking().Single().Status);
    }

    [Fact]
    public async Task Approve_DeactivatedPendingMember_ReturnsConflict()
    {
        await using var fx = await TestFixture.CreateAsync();
        var (ownerId, _, _) = await SeedCompanyAsync(fx, "owner@example.com", pendingCount: 1);
        var pendingRow = fx.Db.Employers.Single(e => e.MembershipStatus == MembershipStatus.Pending);
        pendingRow.IsActive = false;
        await fx.Db.SaveChangesAsync();
        fx.Db.ChangeTracker.Clear();

        var result = await CreateService(fx).ApproveMemberAsync(ownerId, pendingRow.Id);

        Assert.False(result.Success);
        Assert.Equal(ServiceErrorType.Conflict, result.ErrorType);
        Assert.Equal(MembershipStatus.Pending, fx.Db.Employers.AsNoTracking().Single(e => e.Id == pendingRow.Id).MembershipStatus);
    }
}
