using System.Data.Common;
using System.Globalization;
using hotjob.Data;
using hotjob.DTOs.Admin;
using hotjob.Models.Admin;
using hotjob.Models.Job;
using hotjob.Services.Common;
using Microsoft.EntityFrameworkCore;
using MySqlConnector;

namespace hotjob.Services.Admin;

/// <summary>Admin management of the job category catalogue.</summary>
public interface ICategoryAdminService
{
    /// <summary>Categories alphabetically with how many jobs use each; optional name search.</summary>
    Task<ServiceResult<IReadOnlyList<AdminCategoryDto>>> ListAsync(
        string? search = null, CancellationToken cancellationToken = default);

    Task<ServiceResult<AdminCategoryDto>> CreateAsync(
        SaveCategoryRequest request, CancellationToken cancellationToken = default);

    Task<ServiceResult<AdminCategoryDto>> UpdateAsync(
        int categoryId, SaveCategoryRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes an unused category. Refused while any job uses it: the mapping table cascades,
    /// so deleting would silently strip the category from those jobs.
    /// </summary>
    Task<ServiceResult> DeleteAsync(int categoryId, CancellationToken cancellationToken = default);
}

public sealed class CategoryAdminService(
    ApplicationDbContext dbContext,
    IAdminAuditService auditService) : ICategoryAdminService
{
    private const int MaxNameLength = 100;
    private const int MaxDescriptionLength = 500;

    public async Task<ServiceResult<IReadOnlyList<AdminCategoryDto>>> ListAsync(
        string? search = null,
        CancellationToken cancellationToken = default)
    {
        var query = dbContext.JobCategories.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(search))
        {
            var pattern = SqlLike.Contains(search.Trim().ToLower());
            query = query.Where(category =>
                EF.Functions.Like(category.Name.ToLower(), pattern, SqlLike.EscapeCharacter));
        }

        var items = await query
            .OrderBy(category => category.Name)
            .Select(category => new AdminCategoryDto(category.Id, category.Name, category.Description, category.Mappings.Count))
            .ToListAsync(cancellationToken);
        return ServiceResult<IReadOnlyList<AdminCategoryDto>>.Ok(items);
    }

    public async Task<ServiceResult<AdminCategoryDto>> CreateAsync(
        SaveCategoryRequest request,
        CancellationToken cancellationToken = default)
    {
        AdminWriteTransaction.EnsureNone(dbContext);
        var (name, description, errors) = Normalize(request);
        if (errors.Count > 0)
            return ServiceResult<AdminCategoryDto>.Fail(ServiceErrorType.Validation, errors);
        if (await NameTakenAsync(name, exceptId: null, cancellationToken))
            return ServiceResult<AdminCategoryDto>.Fail(ServiceErrorType.Conflict, "A category with this name already exists.");

        var category = new JobCategory { Name = name, Description = description };
        try
        {
            await AdminWriteTransaction.RunAsync(dbContext, async () =>
            {
                dbContext.JobCategories.Add(category);
                await dbContext.SaveChangesAsync(cancellationToken);
                await auditService.LogAsync(
                    AuditActions.CategoryCreate,
                    AuditTargetTypes.Category,
                    category.Id.ToString(CultureInfo.InvariantCulture),
                    $"Created category '{name}'.");
            }, cancellationToken);
        }
        catch (DbUpdateException ex) when (IsNameUniqueViolation(ex))
        {
            // Lost a race with another admin on the unique name index; the transaction was rolled back.
            return ServiceResult<AdminCategoryDto>.Fail(ServiceErrorType.Conflict, "A category with this name already exists.");
        }

        return ServiceResult<AdminCategoryDto>.Ok(new AdminCategoryDto(category.Id, category.Name, category.Description, 0));
    }

    public async Task<ServiceResult<AdminCategoryDto>> UpdateAsync(
        int categoryId,
        SaveCategoryRequest request,
        CancellationToken cancellationToken = default)
    {
        AdminWriteTransaction.EnsureNone(dbContext);
        var (name, description, errors) = Normalize(request);
        if (errors.Count > 0)
            return ServiceResult<AdminCategoryDto>.Fail(ServiceErrorType.Validation, errors);

        var category = await dbContext.JobCategories.FirstOrDefaultAsync(row => row.Id == categoryId, cancellationToken);
        if (category is null)
            return ServiceResult<AdminCategoryDto>.Fail(ServiceErrorType.NotFound, "Category not found.");
        if (await NameTakenAsync(name, exceptId: categoryId, cancellationToken))
            return ServiceResult<AdminCategoryDto>.Fail(ServiceErrorType.Conflict, "A category with this name already exists.");

        var before = category.Name;
        try
        {
            await AdminWriteTransaction.RunAsync(dbContext, async () =>
            {
                category.Name = name;
                category.Description = description;
                await dbContext.SaveChangesAsync(cancellationToken);
                await auditService.LogAsync(
                    AuditActions.CategoryUpdate,
                    AuditTargetTypes.Category,
                    category.Id.ToString(CultureInfo.InvariantCulture),
                    before == name ? $"Updated category '{name}'." : $"Renamed category '{before}' to '{name}'.");
            }, cancellationToken);
        }
        catch (DbUpdateException ex) when (IsNameUniqueViolation(ex))
        {
            return ServiceResult<AdminCategoryDto>.Fail(ServiceErrorType.Conflict, "A category with this name already exists.");
        }

        var jobCount = await dbContext.JobCategoryMappings.CountAsync(mapping => mapping.JobCategoryId == categoryId, cancellationToken);
        return ServiceResult<AdminCategoryDto>.Ok(new AdminCategoryDto(category.Id, category.Name, category.Description, jobCount));
    }

    public async Task<ServiceResult> DeleteAsync(int categoryId, CancellationToken cancellationToken = default)
    {
        AdminWriteTransaction.EnsureNone(dbContext);
        var category = await dbContext.JobCategories.FirstOrDefaultAsync(row => row.Id == categoryId, cancellationToken);
        if (category is null)
            return ServiceResult.Fail(ServiceErrorType.NotFound, "Category not found.");

        var jobCount = await dbContext.JobCategoryMappings.CountAsync(mapping => mapping.JobCategoryId == categoryId, cancellationToken);
        if (jobCount > 0)
        {
            return ServiceResult.Fail(
                ServiceErrorType.Conflict,
                $"Category '{category.Name}' is used by {jobCount} job(s). Move those jobs to another category first.");
        }

        var lostRace = false;
        try
        {
            await AdminWriteTransaction.RunAsync(dbContext, async () =>
            {
                // Guarded inside the transaction: a mapping created after the pre-check must not cascade away.
                var deleted = await dbContext.JobCategories
                    .Where(row => row.Id == categoryId && !dbContext.JobCategoryMappings.Any(mapping => mapping.JobCategoryId == categoryId))
                    .ExecuteDeleteAsync(cancellationToken);
                if (deleted == 0)
                {
                    lostRace = true;
                    throw new DbUpdateConcurrencyException("Category became used concurrently.");
                }
                var trackedCategory = dbContext.ChangeTracker.Entries<JobCategory>()
                    .FirstOrDefault(entry => entry.Entity.Id == categoryId);
                if (trackedCategory is not null)
                    trackedCategory.State = EntityState.Detached;
                await auditService.LogAsync(
                    AuditActions.CategoryDelete,
                    AuditTargetTypes.Category,
                    categoryId.ToString(CultureInfo.InvariantCulture),
                    $"Deleted category '{category.Name}'.");
            }, cancellationToken);
        }
        catch (DbUpdateConcurrencyException) when (lostRace)
        {
            var stillExists = await dbContext.JobCategories.AsNoTracking()
                .AnyAsync(category => category.Id == categoryId, cancellationToken);
            return ServiceResult.Fail(ServiceErrorType.Conflict, stillExists
                ? $"Category '{category.Name}' is used by a job. Move those jobs to another category first."
                : "This category no longer exists. It was already deleted.");
        }

        return ServiceResult.Ok();
    }

    // Only the JobCategories.Name unique index counts as a conflict; every other DbUpdateException
    // (audit insert, FK, storage) must surface instead of being misreported as a name clash.
    private static bool IsNameUniqueViolation(DbUpdateException exception)
    {
        for (Exception? inner = exception.InnerException; inner is not null; inner = inner.InnerException)
        {
            if (inner is MySqlException { ErrorCode: MySqlErrorCode.DuplicateKeyEntry })
                return true;
            if (inner is DbException dbException
                && dbException.Message.Contains("UNIQUE constraint failed: JobCategories.Name", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private Task<bool> NameTakenAsync(string name, int? exceptId, CancellationToken cancellationToken)
    {
        var lowered = name.ToLower();
        return dbContext.JobCategories.AnyAsync(
            category => category.Name.ToLower() == lowered && (exceptId == null || category.Id != exceptId),
            cancellationToken);
    }

    private static (string Name, string? Description, List<string> Errors) Normalize(SaveCategoryRequest? request)
    {
        var errors = new List<string>();
        var name = request?.Name?.Trim() ?? string.Empty;
        var description = string.IsNullOrWhiteSpace(request?.Description) ? null : request.Description.Trim();
        if (name.Length == 0)
            errors.Add("Category name is required.");
        if (name.Length > MaxNameLength)
            errors.Add($"Category name must be {MaxNameLength} characters or fewer.");
        if (description is { Length: > MaxDescriptionLength })
            errors.Add($"Description must be {MaxDescriptionLength} characters or fewer.");
        return (name, description, errors);
    }
}
