using System.Data.Common;
using System.Text.Json;
using hotjob.Data;
using hotjob.DTOs.Candidate;
using hotjob.Models.Resume;
using hotjob.Services.Admin;
using hotjob.Services.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace hotjob.Services.Candidate;

/// <summary>
/// Candidate-scoped resume writes. Every lookup filters by the signed-in
/// candidate's profile id, so passing another candidate's resume id is a
/// not-found rather than an edit.
/// </summary>
public sealed class ResumeService(
    ApplicationDbContext dbContext,
    ICvFileStorage fileStorage,
    TimeProvider timeProvider,
    ILogger<ResumeService> logger,
    IResumeParserService resumeParser) : IResumeService
{
    /// <summary>Maximum number of resumes one candidate may keep.</summary>
    public const int MaxResumes = 5;

    public async Task<ServiceResult<IReadOnlyList<ResumeListItemDto>>> ListAsync(
        string? userId,
        CancellationToken cancellationToken = default)
    {
        var candidate = await ResolveCandidateAsync(userId, cancellationToken);
        if (!candidate.Success)
        {
            return ServiceResult<IReadOnlyList<ResumeListItemDto>>.Fail(
                candidate.ErrorType!.Value, candidate.Errors);
        }

        var resumes = await dbContext.Resumes
            .AsNoTracking()
            .Where(resume => resume.CandidateId == candidate.Data)
            .OrderByDescending(resume => resume.IsPrimary)
            .ThenByDescending(resume => resume.CreatedAt)
            .ThenByDescending(resume => resume.Id)
            .Select(resume => new ResumeListItemDto(
                resume.Id,
                resume.Title,
                resume.Summary,
                resume.FileUrl,
                resume.IsPrimary,
                resume.CreatedAt,
                resume.ResumeSkills.Count,
                resume.Educations.Count,
                resume.WorkExperiences.Count))
            .ToListAsync(cancellationToken);

        return ServiceResult<IReadOnlyList<ResumeListItemDto>>.Ok(resumes);
    }

    public async Task<ServiceResult<ResumeDetailDto>> GetAsync(
        string? userId,
        int resumeId,
        CancellationToken cancellationToken = default)
    {
        var candidate = await ResolveCandidateAsync(userId, cancellationToken);
        if (!candidate.Success)
            return ServiceResult<ResumeDetailDto>.Fail(candidate.ErrorType!.Value, candidate.Errors);

        var detail = await LoadDetailAsync(candidate.Data, resumeId, cancellationToken);
        return detail is null
            ? ServiceResult<ResumeDetailDto>.Fail(ServiceErrorType.NotFound, "Resume not found.")
            : ServiceResult<ResumeDetailDto>.Ok(detail);
    }

    public async Task<ServiceResult<ResumeDetailDto>> CreateAsync(
        string? userId,
        ResumeInput input,
        CancellationToken cancellationToken = default)
    {
        var candidate = await ResolveCandidateAsync(userId, cancellationToken);
        if (!candidate.Success)
            return ServiceResult<ResumeDetailDto>.Fail(candidate.ErrorType!.Value, candidate.Errors);

        var errors = await ValidateInputAsync(input, cancellationToken);
        if (errors.Count > 0)
            return ServiceResult<ResumeDetailDto>.Fail(ServiceErrorType.Validation, errors);

        var createdId = 0;
        await using (var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken))
        {
            try
            {
                if (!await LockCandidateAndRecheckAsync(candidate.Data, userId!, cancellationToken))
                {
                    await transaction.RollbackAsync(cancellationToken);
                    return ServiceResult<ResumeDetailDto>.Fail(
                        ServiceErrorType.Conflict, "This account can no longer make changes.");
                }

                var count = await dbContext.Resumes.CountAsync(
                    resume => resume.CandidateId == candidate.Data, cancellationToken);
                if (count >= MaxResumes)
                {
                    await transaction.RollbackAsync(cancellationToken);
                    return ServiceResult<ResumeDetailDto>.Fail(
                        ServiceErrorType.Conflict,
                        $"You can keep up to {MaxResumes} resumes. Delete a resume you have not used to apply, or update an existing resume from its CV file instead.");
                }

                var hasPrimary = await dbContext.Resumes
                    .AnyAsync(resume => resume.CandidateId == candidate.Data && resume.IsPrimary, cancellationToken);

                var resume = new Resume
                {
                    CandidateId = candidate.Data,
                    Title = input.Title.Trim(),
                    Summary = Normalize(input.Summary),
                    IsPrimary = !hasPrimary,
                    CreatedAt = timeProvider.GetUtcNow().UtcDateTime
                };
                ApplyChildren(resume, input);

                dbContext.Resumes.Add(resume);
                await dbContext.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                createdId = resume.Id;
            }
            catch (Exception exception) when (exception is DbUpdateException or DbException)
            {
                // Unique index on the generated primary column lost the race, or storage was busy.
                try { await transaction.RollbackAsync(CancellationToken.None); }
                finally { dbContext.ChangeTracker.Clear(); }
                return ServiceResult<ResumeDetailDto>.Fail(
                    ServiceErrorType.Conflict,
                    "This resume could not be saved because another change happened at the same time. Try again.");
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                await transaction.RollbackAsync(cancellationToken);
                throw;
            }
        }
        logger.LogInformation("Candidate {CandidateId} created resume {ResumeId}.", candidate.Data, createdId);

        var detail = await LoadDetailAsync(candidate.Data, createdId, cancellationToken);
        return DetailResult(detail);
    }

    public async Task<ServiceResult<ResumeDetailDto>> UpdateAsync(
        string? userId,
        int resumeId,
        ResumeInput input,
        CancellationToken cancellationToken = default,
        bool preserveZeroSkillYears = false)
    {
        var candidate = await ResolveCandidateAsync(userId, cancellationToken);
        if (!candidate.Success)
            return ServiceResult<ResumeDetailDto>.Fail(candidate.ErrorType!.Value, candidate.Errors);

        var errors = await ValidateInputAsync(input, cancellationToken);
        if (errors.Count > 0)
            return ServiceResult<ResumeDetailDto>.Fail(ServiceErrorType.Validation, errors);

        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            if (!await LockCandidateAndRecheckAsync(candidate.Data, userId!, cancellationToken))
            {
                await transaction.RollbackAsync(cancellationToken);
                return ServiceResult<ResumeDetailDto>.Fail(
                    ServiceErrorType.Conflict, "This account can no longer make changes.");
            }

            await LockResumeRowAsync(resumeId, candidate.Data, cancellationToken);
            var resume = await dbContext.Resumes
                .Include(row => row.Educations)
                .Include(row => row.WorkExperiences)
                .Include(row => row.ResumeSkills)
                .FirstOrDefaultAsync(
                    row => row.Id == resumeId && row.CandidateId == candidate.Data,
                    cancellationToken);
            if (resume is null)
            {
                await transaction.RollbackAsync(cancellationToken);
                return ServiceResult<ResumeDetailDto>.Fail(ServiceErrorType.NotFound, "Resume not found.");
            }

            // Opt-in for parse-review flows, whose parsers emit 0 years:
            // retained skills keep saved years. Default callers (manual
            // edits) set years explicitly, so an explicit 0 is respected.
            if (preserveZeroSkillYears)
            {
                var retainedYears = resume.ResumeSkills
                    .ToDictionary(skill => skill.SkillId, skill => skill.YearsOfExperience);
                foreach (var skill in input.Skills.Where(skill => skill.YearsOfExperience == 0))
                {
                    if (retainedYears.TryGetValue(skill.SkillId, out var retainedYear))
                        skill.YearsOfExperience = retainedYear;
                }
            }

            // ponytail: clear children first so re-adding a skill with the same composite key stays trackable.
            var skillsChanged = SkillsChanged(resume.ResumeSkills, input.Skills);
            dbContext.Educations.RemoveRange(resume.Educations);
            dbContext.WorkExperiences.RemoveRange(resume.WorkExperiences);
            dbContext.ResumeSkills.RemoveRange(resume.ResumeSkills);
            await dbContext.SaveChangesAsync(cancellationToken);

            resume.Title = input.Title.Trim();
            resume.Summary = Normalize(input.Summary);
            ApplyChildren(resume, input);
            if (skillsChanged)
            {
                // ponytail: old scores are invalid; the next job view recomputes and upserts them.
                await dbContext.MatchScores
                    .Where(score => score.ResumeId == resumeId)
                    .ExecuteDeleteAsync(cancellationToken);
            }

            await dbContext.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await transaction.RollbackAsync(cancellationToken);
            dbContext.ChangeTracker.Clear();
            logger.LogError(exception, "Update resume {ResumeId} failed.", resumeId);
            throw;
        }

        var detail = await LoadDetailAsync(candidate.Data, resumeId, cancellationToken);
        return DetailResult(detail);
    }

    public async Task<ServiceResult> DeleteAsync(
        string? userId,
        int resumeId,
        CancellationToken cancellationToken = default)
    {
        var candidate = await ResolveCandidateAsync(userId, cancellationToken);
        if (!candidate.Success)
            return ServiceResult.Fail(candidate.ErrorType!.Value, candidate.Errors);

        await DrainPendingRechecksAsync(candidate.Data, cancellationToken);

        string? storedFileUrl;
        await using (var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken))
        {
            try
            {
                if (!await LockCandidateAndRecheckAsync(candidate.Data, userId!, cancellationToken))
                {
                    await transaction.RollbackAsync(cancellationToken);
                    return ServiceResult.Fail(
                        ServiceErrorType.Conflict, "This account can no longer make changes.");
                }

                await LockResumeRowAsync(resumeId, candidate.Data, cancellationToken);
                var resume = await dbContext.Resumes.FirstOrDefaultAsync(
                    row => row.Id == resumeId && row.CandidateId == candidate.Data,
                    cancellationToken);
                if (resume is null)
                {
                    await transaction.RollbackAsync(cancellationToken);
                    return ServiceResult.Fail(ServiceErrorType.NotFound, "Resume not found.");
                }

                var usedToApply = await dbContext.Applications
                    .AnyAsync(application => application.ResumeId == resumeId, cancellationToken);
                if (usedToApply)
                {
                    await transaction.RollbackAsync(cancellationToken);
                    return ServiceResult.Fail(
                        ServiceErrorType.Conflict,
                        "This resume was used to apply for a job, so it can no longer be deleted. Update this resume in place instead (edit it or replace its file); past applications keep their snapshot.");
                }

                storedFileUrl = resume.FileUrl;
                var wasPrimary = resume.IsPrimary;
                dbContext.Resumes.Remove(resume);
                await dbContext.SaveChangesAsync(cancellationToken);

                if (wasPrimary)
                {
                    var replacement = await dbContext.Resumes
                        .Where(row => row.CandidateId == candidate.Data)
                        .OrderByDescending(row => row.CreatedAt)
                        .ThenByDescending(row => row.Id)
                        .FirstOrDefaultAsync(cancellationToken);
                    if (replacement is not null)
                    {
                        replacement.IsPrimary = true;
                        await dbContext.SaveChangesAsync(cancellationToken);
                    }
                }

                await transaction.CommitAsync(cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                await transaction.RollbackAsync(cancellationToken);
                logger.LogError(exception, "Delete resume {ResumeId} failed.", resumeId);
                throw;
            }
        }

        await DeleteFileIfUnreferencedAsync(storedFileUrl, resumeId, candidate.Data, cancellationToken);
        logger.LogInformation("Candidate {CandidateId} deleted resume {ResumeId}.", candidate.Data, resumeId);
        return ServiceResult.Ok();
    }

    public async Task<ServiceResult<ResumeDetailDto>> SetPrimaryAsync(
        string? userId,
        int resumeId,
        CancellationToken cancellationToken = default)
    {
        var candidate = await ResolveCandidateAsync(userId, cancellationToken);
        if (!candidate.Success)
            return ServiceResult<ResumeDetailDto>.Fail(candidate.ErrorType!.Value, candidate.Errors);

        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            // Same candidate-first lock order as Create: serializes primary changes in production.
            await LockCandidateRowAsync(candidate.Data, cancellationToken);
            var resumes = await dbContext.Resumes
                .Where(row => row.CandidateId == candidate.Data)
                .ToListAsync(cancellationToken);
            if (resumes.All(row => row.Id != resumeId))
            {
                await transaction.RollbackAsync(cancellationToken);
                return ServiceResult<ResumeDetailDto>.Fail(ServiceErrorType.NotFound, "Resume not found.");
            }

            // Clear first, then set: the generated-column unique index rejects a transient second primary.
            foreach (var row in resumes)
                row.IsPrimary = false;
            await dbContext.SaveChangesAsync(cancellationToken);
            resumes.Single(row => row.Id == resumeId).IsPrimary = true;
            await dbContext.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is DbUpdateException or DbException)
        {
            try { await transaction.RollbackAsync(CancellationToken.None); }
            finally { dbContext.ChangeTracker.Clear(); }
            return ServiceResult<ResumeDetailDto>.Fail(
                ServiceErrorType.Conflict,
                "The primary resume could not be changed because another change happened at the same time. Try again.");
        }
        var detail = await LoadDetailAsync(candidate.Data, resumeId, cancellationToken);
        return DetailResult(detail);
    }

    public async Task<ServiceResult<ResumeDetailDto>> UploadFileAsync(
        string? userId,
        int resumeId,
        string? fileName,
        long length,
        Stream content,
        CancellationToken cancellationToken = default)
    {
        var candidate = await ResolveCandidateAsync(userId, cancellationToken);
        if (!candidate.Success)
            return ServiceResult<ResumeDetailDto>.Fail(candidate.ErrorType!.Value, candidate.Errors);
        await DrainPendingRechecksAsync(candidate.Data, cancellationToken);

        if (length > CvFileStorage.MaxFileSizeBytes)
        {
            return ServiceResult<ResumeDetailDto>.Fail(
                ServiceErrorType.Validation, "CV files must be 5 MB or smaller.");
        }

        string? previousUrl = null;
        string? storedUrl = null;
        await using (var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken))
        {
            try
            {
                if (!await LockCandidateAndRecheckAsync(candidate.Data, userId!, cancellationToken))
                {
                    await transaction.RollbackAsync(cancellationToken);
                    return ServiceResult<ResumeDetailDto>.Fail(
                        ServiceErrorType.Conflict, "This account can no longer make changes.");
                }

                await LockResumeRowAsync(resumeId, candidate.Data, cancellationToken);
                var resume = await dbContext.Resumes
                    .FirstOrDefaultAsync(
                        row => row.Id == resumeId && row.CandidateId == candidate.Data,
                        cancellationToken);
                if (resume is null)
                {
                    await transaction.RollbackAsync(cancellationToken);
                    return ServiceResult<ResumeDetailDto>.Fail(ServiceErrorType.NotFound, "Resume not found.");
                }

                var stored = await fileStorage.SaveAsync(
                    candidate.Data, fileName, length, content, cancellationToken);
                if (!stored.Success)
                {
                    await transaction.RollbackAsync(cancellationToken);
                    return ServiceResult<ResumeDetailDto>.Fail(stored.ErrorType!.Value, stored.Errors);
                }

                storedUrl = stored.Data;
                previousUrl = resume.FileUrl;
                resume.FileUrl = stored.Data;
                await dbContext.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }
            catch
            {
                await transaction.RollbackAsync(CancellationToken.None);
                if (storedUrl is not null)
                    await fileStorage.DeleteAsync(storedUrl, CancellationToken.None);
                throw;
            }
        }

        var detail = await LoadDetailAsync(candidate.Data, resumeId, cancellationToken);
        if (!string.Equals(previousUrl, storedUrl, StringComparison.Ordinal))
            await DeleteFileIfUnreferencedAsync(previousUrl, resumeId, candidate.Data, cancellationToken);

        return DetailResult(detail);
    }

    /// <summary>
    /// Replaces a resume's file from a fresh upload: the new file is parsed
    /// first and its summary, education, experience and skills replace the
    /// stored structured data in the same transaction as the file swap. A
    /// section the parser found nothing for keeps its existing rows. If
    /// parsing or validation fails, the resume, its structured data and its
    /// current file are left unchanged and a clear error is returned.
    /// </summary>
    public async Task<ServiceResult<ResumeDetailDto>> ReplaceFileAsync(
        string? userId,
        int resumeId,
        string? fileName,
        long length,
        Stream content,
        CancellationToken cancellationToken = default)
    {
        var candidate = await ResolveCandidateAsync(userId, cancellationToken);
        if (!candidate.Success)
            return ServiceResult<ResumeDetailDto>.Fail(candidate.ErrorType!.Value, candidate.Errors);
        await DrainPendingRechecksAsync(candidate.Data, cancellationToken);

        if (length > CvFileStorage.MaxFileSizeBytes)
        {
            return ServiceResult<ResumeDetailDto>.Fail(
                ServiceErrorType.Validation, "CV files must be 5 MB or smaller.");
        }

        // Bounded, validated read first: the reported length is caller input,
        // so never copy the raw stream unbounded into memory.
        var validated = await CvFileValidation.ReadValidatedAsync(content, fileName, cancellationToken);
        if (!validated.Success)
        {
            var validationErrors = new List<string>
            {
                "We could not read the new CV file, so your existing resume was not changed."
            };
            validationErrors.AddRange(validated.Errors.Where(error => !string.IsNullOrWhiteSpace(error)));
            return ServiceResult<ResumeDetailDto>.Fail(
                validated.ErrorType ?? ServiceErrorType.Validation, validationErrors);
        }
        var fileBytes = validated.Data!.Bytes;

        // Parse before touching storage or the row, so an unreadable file
        // cannot strand stale structured data behind a new FileUrl.
        var parsedResult = await resumeParser.ParseAsync(
            userId, new MemoryStream(fileBytes, writable: false), fileName ?? "cv.pdf",
            ResumeParseMode.Rules, cancellationToken);
        if (!parsedResult.Success || parsedResult.Data is null)
        {
            var parseErrors = new List<string>
            {
                "We could not read the new CV file, so your existing resume was not changed."
            };
            parseErrors.AddRange(parsedResult.Errors.Where(error => !string.IsNullOrWhiteSpace(error)));
            return ServiceResult<ResumeDetailDto>.Fail(
                parsedResult.ErrorType ?? ServiceErrorType.Validation, parseErrors);
        }

        var parsed = parsedResult.Data;

        // Store the file before taking DB locks, so storage I/O does not run
        // inside the transaction. AbortAsync deletes it again on any failure.
        var stored = await fileStorage.SaveAsync(
            candidate.Data, fileName, fileBytes.Length,
            new MemoryStream(fileBytes, writable: false), cancellationToken);
        if (!stored.Success)
        {
            return ServiceResult<ResumeDetailDto>.Fail(
                stored.ErrorType!.Value,
                ["We could not update your resume from the new file, so your existing resume was not changed.", .. stored.Errors]);
        }
        var storedUrl = stored.Data;

        string? previousUrl = null;
        var committed = false;
        Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction? transaction = null;

        // Rollback must never mask the cleanup: clear tracked changes so a
        // later SaveChanges cannot flush partially applied children, and
        // delete the newly stored file unless the swap committed. Begun
        // inside the try below so a begin failure also cleans up.
        async Task AbortAsync()
        {
            try { if (transaction is not null) await transaction.RollbackAsync(CancellationToken.None); }
            catch (Exception) { /* already rolled back */ }
            dbContext.ChangeTracker.Clear();
            if (!committed)
            {
                try { await fileStorage.DeleteAsync(storedUrl, CancellationToken.None); }
                catch (Exception)
                {
                    logger.LogWarning("CV cleanup for resume {ResumeId} could not be completed.", resumeId);
                }
            }
            else
            {
                // Ambiguous commit: exactly one of stored/previous is
                // referenced by the row. Record both for recheck;
                // DrainPendingRechecksAsync deletes only the
                // unreferenced one on a later operation.
                try
                {
                    await fileStorage.RecordPendingDeleteAsync(storedUrl, CancellationToken.None);
                    if (!string.IsNullOrWhiteSpace(previousUrl))
                        await fileStorage.RecordPendingDeleteAsync(previousUrl, CancellationToken.None);
                }
                catch (Exception)
                {
                    logger.LogWarning("CV cleanup for resume {ResumeId} could not be completed.", resumeId);
                }
            }
        }

        try
        {
            transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
            if (!await LockCandidateAndRecheckAsync(candidate.Data, userId!, cancellationToken))
            {
                await AbortAsync();
                return ServiceResult<ResumeDetailDto>.Fail(
                    ServiceErrorType.Conflict, "This account can no longer make changes.");
            }

            await LockResumeRowAsync(resumeId, candidate.Data, cancellationToken);
            var resume = await dbContext.Resumes
                .Include(row => row.Educations)
                .Include(row => row.WorkExperiences)
                .Include(row => row.ResumeSkills)
                .FirstOrDefaultAsync(
                    row => row.Id == resumeId && row.CandidateId == candidate.Data,
                    cancellationToken);
            if (resume is null)
            {
                await AbortAsync();
                return ServiceResult<ResumeDetailDto>.Fail(ServiceErrorType.NotFound, "Resume not found.");
            }

            // Merge inside the lock from the tracked resume: a section the
            // parser found nothing for keeps its existing rows instead of
            // being silently deleted by a partial parse, and retained skills
            // keep their saved years when the parser reports none.
            var existingYears = resume.ResumeSkills
                .ToDictionary(skill => skill.SkillId, skill => skill.YearsOfExperience);
            var input = new ResumeInput
            {
                Title = resume.Title,
                Summary = Normalize(parsed.Summary) is not null ? parsed.Summary : resume.Summary,
                Educations = parsed.Educations.Count > 0
                    ? parsed.Educations.Select(entry => new ResumeEducationInput
                    {
                        SchoolName = entry.Value.SchoolName ?? string.Empty,
                        Major = entry.Value.Major ?? CombineMajor(entry.Degree, entry.FieldOfStudy),
                        StartDate = entry.Value.StartDate,
                        EndDate = entry.Value.EndDate,
                        Gpa = entry.Value.Gpa,
                        Description = entry.Value.Description
                    }).ToList()
                    : resume.Educations.Select(entry => new ResumeEducationInput
                    {
                        SchoolName = entry.SchoolName,
                        Major = entry.Major,
                        StartDate = entry.StartDate,
                        EndDate = entry.EndDate,
                        Gpa = entry.Gpa,
                        Description = entry.Description
                    }).ToList(),
                WorkExperiences = parsed.WorkExperiences.Count > 0
                    ? parsed.WorkExperiences.Select(entry => new ResumeWorkExperienceInput
                    {
                        CompanyName = entry.Value.CompanyName ?? string.Empty,
                        JobTitle = entry.Value.JobTitle,
                        StartDate = entry.Value.StartDate,
                        EndDate = entry.IsCurrent ? null : entry.Value.EndDate,
                        Description = entry.Value.Description
                    }).ToList()
                    : resume.WorkExperiences.Select(entry => new ResumeWorkExperienceInput
                    {
                        CompanyName = entry.CompanyName,
                        JobTitle = entry.JobTitle,
                        StartDate = entry.StartDate,
                        EndDate = entry.EndDate,
                        Description = entry.Description
                    }).ToList(),
                Skills = parsed.Skills.Count > 0
                    ? parsed.Skills.Select(skill => new ResumeSkillInput
                    {
                        SkillId = skill.Value.SkillId,
                        YearsOfExperience = skill.Value.YearsOfExperience > 0
                            ? skill.Value.YearsOfExperience
                            : existingYears.GetValueOrDefault(skill.Value.SkillId)
                    }).ToList()
                    : resume.ResumeSkills.Select(skill => new ResumeSkillInput
                    {
                        SkillId = skill.SkillId,
                        YearsOfExperience = skill.YearsOfExperience
                    }).ToList()
            };

            var errors = await ValidateInputAsync(input, cancellationToken);
            if (errors.Count > 0)
            {
                await AbortAsync();
                return ServiceResult<ResumeDetailDto>.Fail(
                    ServiceErrorType.Validation,
                    ["We could not update your resume from the new file, so your existing resume was not changed.", .. errors]);
            }

            var skillsChanged = SkillsChanged(resume.ResumeSkills, input.Skills);
            dbContext.Educations.RemoveRange(resume.Educations);
            dbContext.WorkExperiences.RemoveRange(resume.WorkExperiences);
            dbContext.ResumeSkills.RemoveRange(resume.ResumeSkills);
            await dbContext.SaveChangesAsync(cancellationToken);

            previousUrl = resume.FileUrl;
            resume.FileUrl = storedUrl;
            resume.Summary = Normalize(input.Summary);
            ApplyChildren(resume, input);
            if (skillsChanged)
            {
                await dbContext.MatchScores
                    .Where(score => score.ResumeId == resumeId)
                    .ExecuteDeleteAsync(cancellationToken);
            }

            await dbContext.SaveChangesAsync(cancellationToken);
            // Mark committed before the call: if CommitAsync throws after
            // the server committed, cleanup must leak an orphan file
            // rather than delete the file the committed row references.
            committed = true;
            await transaction!.CommitAsync(cancellationToken);
        }
        catch
        {
            await AbortAsync();
            throw;
        }
        finally
        {
            if (transaction is not null)
                await transaction.DisposeAsync();
        }

        // The swap already committed: clean up the previous file even if
        // reloading the detail fails, then surface that failure.
        ResumeDetailDto? detail = null;
        Exception? loadFailure = null;
        try { detail = await LoadDetailAsync(candidate.Data, resumeId, cancellationToken); }
        catch (Exception exception) { loadFailure = exception; }

        if (!string.Equals(previousUrl, storedUrl, StringComparison.Ordinal))
            await DeleteFileIfUnreferencedAsync(previousUrl, resumeId, candidate.Data, cancellationToken);

        if (loadFailure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(loadFailure).Throw();

        return DetailResult(detail);
    }

    public async Task<ServiceResult<ResumeDetailDto>> RemoveResumeFileAsync(
        string? userId,
        int resumeId,
        CancellationToken cancellationToken = default)
    {
        var candidate = await ResolveCandidateAsync(userId, cancellationToken);
        if (!candidate.Success)
            return ServiceResult<ResumeDetailDto>.Fail(candidate.ErrorType!.Value, candidate.Errors);

        await DrainPendingRechecksAsync(candidate.Data, cancellationToken);

        string? previousUrl = null;
        await using (var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken))
        {
            try
            {
                await LockResumeRowAsync(resumeId, candidate.Data, cancellationToken);
                var resume = await dbContext.Resumes.FirstOrDefaultAsync(
                    row => row.Id == resumeId && row.CandidateId == candidate.Data, cancellationToken);
                if (resume is null)
                {
                    await transaction.RollbackAsync(cancellationToken);
                    return ServiceResult<ResumeDetailDto>.Fail(ServiceErrorType.NotFound, "Resume not found.");
                }

                previousUrl = resume.FileUrl;
                if (!string.IsNullOrWhiteSpace(previousUrl))
                {
                    if (!await dbContext.ResumeSkills.AnyAsync(row => row.ResumeId == resumeId, cancellationToken))
                    {
                        await transaction.RollbackAsync(cancellationToken);
                        return ServiceResult<ResumeDetailDto>.Fail(ServiceErrorType.Validation,
                            "Add and save at least one skill before removing the attached file.");
                    }

                    resume.FileUrl = null;
                    await dbContext.SaveChangesAsync(cancellationToken);
                }

                await transaction.CommitAsync(cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                await transaction.RollbackAsync(cancellationToken);
                throw;
            }
        }

        var detail = await LoadDetailAsync(candidate.Data, resumeId, cancellationToken);
        await DeleteFileIfUnreferencedAsync(previousUrl, resumeId, candidate.Data, cancellationToken);
        return DetailResult(detail);
    }

    private static ServiceResult<ResumeDetailDto> DetailResult(ResumeDetailDto? detail) =>
        detail is null
            ? ServiceResult<ResumeDetailDto>.Fail(ServiceErrorType.NotFound, "Resume not found.")
            : ServiceResult<ResumeDetailDto>.Ok(detail);

    // Serialize per-resume file operations: the row lock is held by the
    // caller's transaction until the FileUrl commit and the
    // reference-check/delete decision are done.
    // Candidate touch-lock first (same statement/order as erasure), then recheck:
    // a writer queued behind an erasure transaction sees the erased account here.
    private async Task<bool> LockCandidateAndRecheckAsync(
        int candidateId, string userId, CancellationToken cancellationToken)
    {
        await dbContext.Candidates
            .Where(row => row.Id == candidateId)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(row => row.FullName, row => row.FullName),
                cancellationToken);

        var account = await dbContext.Candidates
            .AsNoTracking()
            .Where(row => row.Id == candidateId && row.UserId == userId)
            .Select(row => new { row.User.IsActive, row.User.Email })
            .FirstOrDefaultAsync(cancellationToken);

        return account is { IsActive: true }
            && !AdminPrivacyService.IsAnonymizedEmail(account.Email);
    }
    private async Task LockResumeRowAsync(int resumeId, int candidateId, CancellationToken cancellationToken)
    {
        if ((dbContext.Database.ProviderName?.Contains("MySql", StringComparison.OrdinalIgnoreCase)) == true)
        {
            await dbContext.Database.SqlQueryRaw<int>(
                "SELECT Id FROM Resumes WHERE Id = @p0 AND CandidateId = @p1 FOR UPDATE",
                resumeId, candidateId)
                .ToListAsync(cancellationToken);
            return;
        }

        // SQLite: a same-value update as the transaction's first write takes
        // the database write lock until commit (same pattern as the applicant
        // repository lock).
        await dbContext.Resumes
            .Where(row => row.Id == resumeId && row.CandidateId == candidateId)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(row => row.FileUrl, row => row.FileUrl),
                cancellationToken);
    }

    // Takes the candidate row lock (candidate before resume, everywhere) so cap/primary
    // recounts and promotions in this transaction cannot race another primary writer.
    private Task LockCandidateRowAsync(int candidateId, CancellationToken cancellationToken) =>
        dbContext.Candidates
            .Where(row => row.Id == candidateId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.FullName, row => row.FullName), cancellationToken);

    private async Task DeleteStoredFileAsync(string? fileUrl, int resumeId, CancellationToken cancellationToken)
    {
        if (!await fileStorage.DeleteAsync(fileUrl, cancellationToken))
            logger.LogWarning("Could not delete stored CV file for resume {ResumeId} during cleanup.", resumeId);
    }

    private async Task DeleteFileIfUnreferencedAsync(
        string? fileUrl, int resumeId, int candidateId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(fileUrl))
            return;

        try
        {
            if (await IsFileStillReferencedAsync(fileUrl, candidateId, cancellationToken))
                return;

            if (!await fileStorage.DeleteAsync(fileUrl, cancellationToken))
            {
                logger.LogWarning("CV cleanup for resume {ResumeId} could not be completed; the saved change remains successful.",
                    resumeId);
            }

        }
        catch (Exception)
        {
            // The database write already succeeded. Keep the file on uncertainty or cleanup failure
            // and record it for a rechecked retry on a later file operation.
            // Do not log snapshot JSON, file URLs or exception messages containing personal data.
            logger.LogWarning("CV cleanup for resume {ResumeId} could not be completed; the saved change remains successful.",
                resumeId);
            try
            {
                await fileStorage.RecordPendingDeleteAsync(fileUrl, CancellationToken.None);
            }
            catch (Exception)
            {
                logger.LogWarning("CV cleanup recording for resume {ResumeId} could not be completed.", resumeId);
            }
        }
    }

    private async Task<bool> IsFileStillReferencedAsync(
        string fileUrl, int candidateId, CancellationToken cancellationToken)
    {
        if (await dbContext.Resumes.AnyAsync(row => row.FileUrl == fileUrl, cancellationToken)
            || await dbContext.Applications.AnyAsync(
                row => row.SnapshotFileUrl == fileUrl, cancellationToken))
            return true;

        // JSON may be escaped or use camelCase. Parse it rather than searching its raw text.
        // Null JSON is legacy data covered by SnapshotFileUrl; unknown non-null JSON is unsafe.
        var snapshots = await dbContext.Applications.AsNoTracking()
            .Where(row => row.CandidateId == candidateId && row.SnapshotJson != null)
            .Select(row => row.SnapshotJson!)
            .ToListAsync(cancellationToken);
        foreach (var json in snapshots)
        {
            if (SnapshotMayReferenceFile(json, fileUrl))
                return true;
        }
        return false;
    }

    private async Task DrainPendingRechecksAsync(int candidateId, CancellationToken cancellationToken)
    {
        try
        {
            var urls = await fileStorage.ReadPendingRecheckUrlsAsync(cancellationToken);
            foreach (var url in urls)
            {
                if (!TryParseOwnerCandidateId(url, out var ownerId) || ownerId != candidateId)
                    continue;

                bool referenced;
                try
                {
                    referenced = await IsFileStillReferencedAsync(url, candidateId, cancellationToken);
                }
                catch (Exception)
                {
                    continue;
                }

                // Only complete the recheck when referenced (nothing to delete)
                // or the delete succeeded. A failed delete records a plain
                // pending entry; completing unconditionally would erase it and
                // lose the retry.
                if (referenced || await fileStorage.DeleteAsync(url, cancellationToken))
                    await fileStorage.CompletePendingRecheckAsync(url, cancellationToken);
            }
        }
        catch (Exception)
        {
            logger.LogWarning("Pending CV cleanup for candidate {CandidateId} could not be completed.", candidateId);
        }
    }

    private static bool TryParseOwnerCandidateId(string? fileUrl, out int candidateId)
    {
        candidateId = 0;
        if (string.IsNullOrWhiteSpace(fileUrl)
            || !fileUrl.StartsWith(CvFileStorage.PublicPrefix, StringComparison.Ordinal))
            return false;
        var remainder = fileUrl[CvFileStorage.PublicPrefix.Length..];
        var slash = remainder.IndexOf('/');
        return slash > 0 && int.TryParse(remainder[..slash], out candidateId);
    }
    private static bool SnapshotMayReferenceFile(string json, string fileUrl)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return true;

            var foundFileUrl = false;
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (!string.Equals(property.Name, "FileUrl", StringComparison.OrdinalIgnoreCase))
                    continue;

                foundFileUrl = true;
                if (property.Value.ValueKind == JsonValueKind.Null)
                    continue;
                if (property.Value.ValueKind != JsonValueKind.String
                    || string.Equals(property.Value.GetString(), fileUrl, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return !foundFileUrl;
        }
        catch (JsonException)
        {
            return true;
        }
    }

    public async Task<ServiceResult<IReadOnlyList<SkillOptionDto>>> ListSkillsAsync(
        CancellationToken cancellationToken = default)
    {
        var skills = await dbContext.Skills
            .AsNoTracking()
            .OrderBy(skill => skill.Name)
            .Select(skill => new SkillOptionDto(skill.Id, skill.Name, skill.Category))
            .ToListAsync(cancellationToken);

        return ServiceResult<IReadOnlyList<SkillOptionDto>>.Ok(skills);
    }

    private async Task<ServiceResult<int>> ResolveCandidateAsync(
        string? userId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(userId))
            return ServiceResult<int>.Fail(ServiceErrorType.Unauthorized, "Not signed in.");

        var candidate = await dbContext.Candidates
            .Where(candidate => candidate.UserId == userId)
            .Select(candidate => new { candidate.Id, candidate.User.IsActive })
            .FirstOrDefaultAsync(cancellationToken);

        if (candidate is null)
            return ServiceResult<int>.Fail(ServiceErrorType.NotFound, "Candidate profile not found.");
        if (!candidate.IsActive)
            return ServiceResult<int>.Fail(ServiceErrorType.Unauthorized, "This account is inactive.");

        return ServiceResult<int>.Ok(candidate.Id);
    }

    private async Task<ResumeDetailDto?> LoadDetailAsync(
        int candidateId,
        int resumeId,
        CancellationToken cancellationToken)
    {
        var resume = await dbContext.Resumes
            .AsNoTracking()
            .Include(row => row.Educations)
            .Include(row => row.WorkExperiences)
            .Include(row => row.ResumeSkills).ThenInclude(skill => skill.Skill)
            .FirstOrDefaultAsync(
                row => row.Id == resumeId && row.CandidateId == candidateId,
                cancellationToken);
        if (resume is null)
            return null;

        return new ResumeDetailDto
        {
            Id = resume.Id,
            Title = resume.Title,
            Summary = resume.Summary,
            FileUrl = resume.FileUrl,
            IsPrimary = resume.IsPrimary,
            CreatedAt = resume.CreatedAt,
            Educations = resume.Educations
                .OrderBy(entry => entry.StartDate)
                .ThenBy(entry => entry.Id)
                .Select(entry => new ResumeEducationItemDto(
                    entry.Id,
                    entry.SchoolName,
                    entry.Major,
                    entry.StartDate,
                    entry.EndDate,
                    entry.Gpa,
                    entry.Description))
                .ToArray(),
            WorkExperiences = resume.WorkExperiences
                .OrderByDescending(entry => entry.StartDate)
                .ThenByDescending(entry => entry.Id)
                .Select(entry => new ResumeWorkExperienceItemDto(
                    entry.Id,
                    entry.CompanyName,
                    entry.JobTitle,
                    entry.StartDate,
                    entry.EndDate,
                    entry.Description))
                .ToArray(),
            Skills = resume.ResumeSkills
                .OrderBy(skill => skill.Skill.Name)
                .Select(skill => new ResumeSkillItemDto(
                    skill.SkillId,
                    skill.Skill.Name,
                    skill.YearsOfExperience))
                .ToArray()
        };
    }

    private static bool SkillsChanged(
        IEnumerable<ResumeSkill> existing,
        IReadOnlyCollection<ResumeSkillInput> incoming)
    {
        var before = existing
            .OrderBy(skill => skill.SkillId)
            .Select(skill => (skill.SkillId, skill.YearsOfExperience))
            .ToArray();
        var after = incoming
            .OrderBy(skill => skill.SkillId)
            .Select(skill => (skill.SkillId, skill.YearsOfExperience))
            .ToArray();
        return !before.SequenceEqual(after);
    }

    private static void ApplyChildren(Resume resume, ResumeInput input)
    {
        resume.Educations = input.Educations
            .Select(entry => new Education
            {
                SchoolName = entry.SchoolName.Trim(),
                Major = Normalize(entry.Major),
                StartDate = entry.StartDate,
                EndDate = entry.EndDate,
                Gpa = entry.Gpa,
                Description = Normalize(entry.Description)
            })
            .ToList();
        resume.WorkExperiences = input.WorkExperiences
            .Select(entry => new WorkExperience
            {
                CompanyName = entry.CompanyName.Trim(),
                JobTitle = Normalize(entry.JobTitle),
                StartDate = entry.StartDate,
                EndDate = entry.EndDate,
                Description = Normalize(entry.Description)
            })
            .ToList();
        resume.ResumeSkills = input.Skills
            .Select(skill => new ResumeSkill
            {
                SkillId = skill.SkillId,
                YearsOfExperience = skill.YearsOfExperience
            })
            .ToList();
    }

    private async Task<List<string>> ValidateInputAsync(ResumeInput? input, CancellationToken cancellationToken)
    {
        var errors = new List<string>();
        if (input is null)
        {
            errors.Add("Resume data is required.");
            return errors;
        }

        var title = input.Title?.Trim() ?? string.Empty;
        if (title.Length == 0)
            errors.Add("Resume title is required.");
        else if (title.Length > 200)
            errors.Add("Resume title must be at most 200 characters.");

        if (Normalize(input.Summary)?.Length > 2000)
            errors.Add("Resume summary must be at most 2000 characters.");

        if (input.Educations.Count > 20)
            errors.Add("A resume can have at most 20 education entries.");
        for (var index = 0; index < input.Educations.Count; index++)
        {
            var entry = input.Educations[index];
            var label = $"Education entry {index + 1}";
            if (string.IsNullOrWhiteSpace(entry.SchoolName))
                errors.Add($"{label}: school name is required.");
            else if (entry.SchoolName.Trim().Length > 200)
                errors.Add($"{label}: school name must be at most 200 characters.");
            if (Normalize(entry.Major)?.Length > 200)
                errors.Add($"{label}: major must be at most 200 characters.");
            if (Normalize(entry.Description)?.Length > 2000)
                errors.Add($"{label}: description must be at most 2000 characters.");
            if (entry.Gpa is < 0 or > 4)
                errors.Add($"{label}: GPA must be between 0 and 4.");
            if (entry.StartDate.HasValue && entry.EndDate.HasValue && entry.EndDate < entry.StartDate)
                errors.Add($"{label}: end date cannot be before the start date.");
        }

        if (input.WorkExperiences.Count > 20)
            errors.Add("A resume can have at most 20 work experience entries.");
        for (var index = 0; index < input.WorkExperiences.Count; index++)
        {
            var entry = input.WorkExperiences[index];
            var label = $"Work experience entry {index + 1}";
            if (string.IsNullOrWhiteSpace(entry.CompanyName))
                errors.Add($"{label}: company name is required.");
            else if (entry.CompanyName.Trim().Length > 200)
                errors.Add($"{label}: company name must be at most 200 characters.");
            if (Normalize(entry.JobTitle)?.Length > 200)
                errors.Add($"{label}: job title must be at most 200 characters.");
            if (Normalize(entry.Description)?.Length > 2000)
                errors.Add($"{label}: description must be at most 2000 characters.");
            if (entry.StartDate.HasValue && entry.EndDate.HasValue && entry.EndDate < entry.StartDate)
                errors.Add($"{label}: end date cannot be before the start date.");
        }

        if (input.Skills.Count == 0)
            errors.Add("At least one skill is required.");

        var duplicateSkillIds = input.Skills
            .GroupBy(skill => skill.SkillId)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToArray();
        if (duplicateSkillIds.Length > 0)
            errors.Add("Each skill can only be added once per resume.");

        foreach (var skill in input.Skills)
        {
            if (skill.SkillId <= 0)
                errors.Add("Choose a valid skill.");
            if (skill.YearsOfExperience is < 0 or > 50)
                errors.Add("Skill experience must be between 0 and 50 years.");
        }

        var skillIds = input.Skills
            .Select(skill => skill.SkillId)
            .Where(id => id > 0)
            .Distinct()
            .ToList();
        if (skillIds.Count > 0)
        {
            var existing = await dbContext.Skills
                .Where(skill => skillIds.Contains(skill.Id))
                .Select(skill => skill.Id)
                .ToListAsync(cancellationToken);
            if (existing.Count != skillIds.Count)
                errors.Add("One or more selected skills no longer exist.");
        }

        return errors;
    }

    private static string? CombineMajor(string? degree, string? fieldOfStudy)
    {
        var degreeValue = Normalize(degree);
        var fieldValue = Normalize(fieldOfStudy);
        if (degreeValue is null)
            return fieldValue;
        if (fieldValue is null || string.Equals(degreeValue, fieldValue, StringComparison.OrdinalIgnoreCase))
            return degreeValue;
        var major = $"{degreeValue} - {fieldValue}";
        return major.Length > 200 ? major[..200] : major;
    }

    private static string? Normalize(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
