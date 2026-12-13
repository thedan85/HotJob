using hotjob.Data;
using hotjob.DTOs.Employer;
using hotjob.Repositories.Employer;
using hotjob.Services.Common;
using Microsoft.EntityFrameworkCore;

namespace hotjob.Services.Employer;

/// <summary>
/// Candidate discovery for approved employers. Search is cross-company by design (a marketplace
/// of opted-in profiles), but every call is gated on Active membership of an Approved company.
/// </summary>
public sealed class CandidateSearchService(
    ApplicationDbContext dbContext,
    IApplicantRepository applicantRepository,
    TimeProvider timeProvider) : ICandidateSearchService
{
    private const int DefaultPageSize = 10;
    private const int MaxPageSize = 50;

    public async Task<ServiceResult<PagedResult<CandidateSearchItemDto>>> SearchAsync(
        string? userId,
        CandidateSearchQuery query,
        CancellationToken cancellationToken = default)
    {
        var employer = await EmployerGuard.RequireActiveAsync(applicantRepository, userId, cancellationToken);
        if (!employer.Success)
        {
            return ServiceResult<PagedResult<CandidateSearchItemDto>>.Fail(
                employer.ErrorType!.Value, employer.Errors);
        }

        var page = Math.Max(query.Page, 1);
        var pageSize = Math.Clamp(query.PageSize <= 0 ? DefaultPageSize : query.PageSize, 1, MaxPageSize);
        var skillIds = await ResolveSkillIdsAsync(query, cancellationToken);
        var skillIdSet = skillIds.ToHashSet();
        var now = timeProvider.GetUtcNow().UtcDateTime;

        var candidates = dbContext.Candidates
            .AsNoTracking()
            .Where(candidate => candidate.IsDiscoverable && candidate.User.IsActive);

        if (skillIdSet.Count > 0)
        {
            candidates = candidates.Where(candidate => candidate.Resumes
                .Any(resume => resume.ResumeSkills.Any(skill => skillIdSet.Contains(skill.SkillId))));
        }

        if (!string.IsNullOrWhiteSpace(query.Keyword))
        {
            var pattern = SqlLike.Contains(query.Keyword);
            candidates = candidates.Where(candidate =>
                (candidate.Position != null && EF.Functions.Like(candidate.Position, pattern, SqlLike.EscapeCharacter))
                || (candidate.Summary != null && EF.Functions.Like(candidate.Summary, pattern, SqlLike.EscapeCharacter))
                || candidate.Resumes.Any(resume => resume.ResumeSkills
                    .Any(skill => EF.Functions.Like(skill.Skill.Name, pattern, SqlLike.EscapeCharacter))));
        }

        var orderedQuery = candidates
            .OrderByDescending(candidate => candidate.BoostUntil != null && candidate.BoostUntil > now)
            .ThenByDescending(candidate => candidate.Id);

        List<CandidateRow> rows;
        int totalCount;
        if (query.MinYears is { } minYears && minYears > 0)
        {
            // Per-skill max is aggregated in the database; only the small
            // (candidate, skill, maxYears) rows are materialized to apply the
            // MinYears sum filter, then paging happens before detail fetches.
            var basics = await orderedQuery
                .Select(candidate => new { candidate.Id, candidate.BoostUntil })
                .ToListAsync(cancellationToken);
            var basicIds = basics.Select(row => row.Id).ToList();
            var aggregated = basicIds.Count == 0
                ? new List<SkillRow>()
                : await dbContext.ResumeSkills
                    .AsNoTracking()
                    .Where(skill => basicIds.Contains(skill.Resume.CandidateId)
                        && (skillIdSet.Count == 0 || skillIdSet.Contains(skill.SkillId)))
                    .GroupBy(skill => new { skill.Resume.CandidateId, skill.SkillId, skill.Skill.Name })
                    .Select(group => new SkillRow(
                        group.Key.CandidateId, group.Key.SkillId, group.Key.Name, group.Max(skill => skill.YearsOfExperience)))
                    .ToListAsync(cancellationToken);
            var matchingYearsByCandidate = aggregated
                .GroupBy(row => row.CandidateId)
                .ToDictionary(group => group.Key, group => group.Sum(row => row.YearsOfExperience));
            var filteredIds = basics
                .Where(row => matchingYearsByCandidate.GetValueOrDefault(row.Id) >= minYears)
                .Select(row => row.Id)
                .ToList();
            totalCount = filteredIds.Count;
            var pageIds = filteredIds.Skip((page - 1) * pageSize).Take(pageSize).ToList();
            var pageRows = pageIds.Count == 0
                ? new List<CandidateRow>()
                : await orderedQuery
                    .Where(candidate => pageIds.Contains(candidate.Id))
                    .Select(candidate => new CandidateRow(
                        candidate.Id, candidate.FullName, candidate.Position, candidate.Summary,
                        candidate.AvatarUrl, candidate.PremiumUntil, candidate.BoostUntil))
                    .ToListAsync(cancellationToken);
            rows = pageIds
                .Select(id => pageRows.FirstOrDefault(row => row.Id == id))
                .Where(row => row is not null)
                .Select(row => row!)
                .ToList();
        }
        else
        {
            totalCount = await orderedQuery.CountAsync(cancellationToken);
            rows = await orderedQuery
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .Select(candidate => new CandidateRow(
                    candidate.Id, candidate.FullName, candidate.Position, candidate.Summary,
                    candidate.AvatarUrl, candidate.PremiumUntil, candidate.BoostUntil))
                .ToListAsync(cancellationToken);
        }

        var candidateIds = rows.Select(row => row.Id).ToList();
        var skillRows = candidateIds.Count == 0
            ? new List<SkillRow>()
            : await dbContext.ResumeSkills
                .AsNoTracking()
                .Where(skill => candidateIds.Contains(skill.Resume.CandidateId))
                .Select(skill => new SkillRow(
                    skill.Resume.CandidateId,
                    skill.SkillId,
                    skill.Skill.Name,
                    skill.YearsOfExperience))
                .ToListAsync(cancellationToken);

        var skillsByCandidate = skillRows
            .GroupBy(row => row.CandidateId)
            .ToDictionary(
                group => group.Key,
                group => group
                    .GroupBy(row => row.SkillId)
                    .Select(skill => new CandidateSearchSkillDto(
                        skill.Key,
                        skill.First().Name,
                        skill.Max(row => row.YearsOfExperience)))
                    .OrderByDescending(skill => skill.YearsOfExperience)
                    .ThenBy(skill => skill.Name, StringComparer.OrdinalIgnoreCase)
                    .ToList());

        var items = rows.Select(row =>
        {
            var skills = skillsByCandidate.GetValueOrDefault(row.Id) ?? [];
            return new CandidateSearchItemDto(
                row.Id,
                row.FullName,
                row.Position,
                row.Summary,
                row.AvatarUrl,
                skills,
                skills.Sum(skill => skill.YearsOfExperience),
                row.PremiumUntil is { } premiumUntil && premiumUntil > now,
                row.BoostUntil is { } boostUntil && boostUntil > now);
        }).ToList();

        return ServiceResult<PagedResult<CandidateSearchItemDto>>.Ok(new PagedResult<CandidateSearchItemDto>
        {
            Items = items,
            Page = page,
            PageSize = pageSize,
            TotalCount = totalCount,
            TotalPages = (int)Math.Ceiling(totalCount / (double)pageSize)
        });
    }

    public async Task<ServiceResult<IReadOnlyList<CandidateSearchSkillFilterDto>>> GetFilterSkillsAsync(
        string? userId,
        CancellationToken cancellationToken = default)
    {
        var employer = await EmployerGuard.RequireActiveAsync(applicantRepository, userId, cancellationToken);
        if (!employer.Success)
        {
            return ServiceResult<IReadOnlyList<CandidateSearchSkillFilterDto>>.Fail(
                employer.ErrorType!.Value, employer.Errors);
        }

        var skills = await dbContext.Skills
            .AsNoTracking()
            .Where(skill => skill.ResumeSkills.Any(row => row.Resume.Candidate.IsDiscoverable && row.Resume.Candidate.User.IsActive))
            .OrderBy(skill => skill.Name)
            .Select(skill => new CandidateSearchSkillFilterDto(skill.Id, skill.Name, skill.Category))
            .ToListAsync(cancellationToken);

        return ServiceResult<IReadOnlyList<CandidateSearchSkillFilterDto>>.Ok(skills);
    }

    public async Task<ServiceResult<bool>> SetDiscoverableAsync(
        string? userId,
        bool isDiscoverable,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            return ServiceResult<bool>.Fail(ServiceErrorType.Unauthorized, "Not signed in.");
        }

        var candidate = await dbContext.Candidates
            .FirstOrDefaultAsync(row => row.UserId == userId, cancellationToken);
        if (candidate is null)
        {
            return ServiceResult<bool>.Fail(ServiceErrorType.NotFound, "Candidate profile not found.");
        }

        candidate.IsDiscoverable = isDiscoverable;
        await dbContext.SaveChangesAsync(cancellationToken);
        return ServiceResult<bool>.Ok(candidate.IsDiscoverable);
    }

    private async Task<List<int>> ResolveSkillIdsAsync(
        CandidateSearchQuery query,
        CancellationToken cancellationToken)
    {
        var skillIds = (query.SkillIds ?? Array.Empty<int>())
            .Where(id => id > 0)
            .Distinct()
            .ToList();

        var names = (query.SkillNames ?? Array.Empty<string>())
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (names.Count == 0)
        {
            return skillIds;
        }

        // ponytail: the skill table is a small reference table; loading it avoids relying on
        // provider-specific case-insensitive comparison for name filters.
        var allSkills = await dbContext.Skills
            .AsNoTracking()
            .Select(skill => new { skill.Id, skill.Name })
            .ToListAsync(cancellationToken);
        skillIds.AddRange(allSkills.Where(skill => names.Contains(skill.Name)).Select(skill => skill.Id));

        return skillIds.Distinct().ToList();
    }

    private sealed record CandidateRow(
        int Id,
        string FullName,
        string? Position,
        string? Summary,
        string? AvatarUrl,
        DateTime? PremiumUntil,
        DateTime? BoostUntil);

    private sealed record SkillRow(int CandidateId, int SkillId, string Name, int YearsOfExperience);
}
