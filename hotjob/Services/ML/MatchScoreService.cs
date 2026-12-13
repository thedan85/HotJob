using System.Globalization;
using System.Text.Json;
using hotjob.Data;
using hotjob.DTOs.ML;
using hotjob.Models;
using hotjob.Models.Admin;
using hotjob.Models.Application;
using hotjob.Models.Job;
using hotjob.Models.ML;
using hotjob.Services.Admin;
using hotjob.Services.Billing;
using hotjob.Services.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.ML;
using Microsoft.ML.Trainers.FastTree;

namespace hotjob.Services.ML;

/// <summary>
/// Match scoring and training (contract D9). The primary percentage is always
/// weighted skill coverage; the FastTree model's raw prediction is a separate,
/// optional signal exposed only through the Premium advanced breakdown. Model
/// access is delegated to <see cref="IMatchModelStore"/> so circuits share one model.
/// </summary>
public sealed class MatchScoreService(
    ApplicationDbContext dbContext,
    IMatchModelStore modelStore,
    ICandidatePremiumService premiumService,
    IOptions<MatchScoreOptions> options,
    TimeProvider timeProvider,
    ILogger<MatchScoreService> logger,
    IAdminAuditService? adminAuditService = null) : IMatchScoreService
{
    // Serialises retrains across circuits: MatchScoreService is scoped, so an
    // instance lock would not stop two admins training at the same time.
    private static readonly SemaphoreSlim TrainLock = new(1, 1);
    /// <summary>Legacy marker for pre-versioning weighted-rule rows; never written now.</summary>
    public const string WeightedRuleAlgorithm = "weighted-rule";

    /// <summary>Marker for the current primary percentage: weighted skill coverage.</summary>
    public const string CoverageAlgorithm = Models.ML.MatchScore.CoverageAlgorithm;

    /// <summary>True only for rows whose percentage is current weighted skill coverage.</summary>
    public static bool IsCurrentCoverageAlgorithm(string? algorithm) =>
        Models.ML.MatchScore.IsCurrentCoverageAlgorithm(algorithm);

    /// <summary>Prefix of the algorithm marker used by legacy FastTree-backed scores.</summary>
    public const string ModelAlgorithm = "FastTreeBinary";

    /// <summary>Algorithm marker including the active model version.</summary>
    public static string ModelAlgorithmFor(string version) => $"{ModelAlgorithm}:{version}";

    /// <summary>Recognises both legacy and versioned FastTree markers (stale rows only).</summary>
    public static bool IsModelAlgorithm(string? algorithm) =>
        algorithm == ModelAlgorithm
        || (algorithm?.StartsWith(ModelAlgorithm + ":", StringComparison.Ordinal) ?? false);

    private const int MinimumPerClass = 5;
    private const int MinimumTestRows = 10;
    private const int SplitSeed = 20261027;
    private const double TestFraction = 0.2;
    // Marker domains: synthetic demo users and erased accounts never train the model.
    private const string SyntheticEmailDomain = "@example.invalid";
    private const string DeletedEmailDomain = "@deleted.invalid";

    public async Task<ServiceResult<MatchScoreDto>> GetAsync(
        string? userId,
        int jobId,
        int? resumeId = null,
        CancellationToken cancellationToken = default)
    {
        var candidate = await ResolveCandidateIdAsync(userId, cancellationToken);
        if (!candidate.Success)
        {
            return ServiceResult<MatchScoreDto>.Fail(candidate.ErrorType!.Value, candidate.Errors);
        }

        var scored = await ScoreAsync(candidate.Data, jobId, resumeId, includeModelPrediction: false, requirePublished: true, cancellationToken);
        return scored.Success
            ? ServiceResult<MatchScoreDto>.Ok(scored.Data!.Score)
            : ServiceResult<MatchScoreDto>.Fail(scored.ErrorType!.Value, scored.Errors);
    }

    public async Task<ServiceResult<MatchScoreDto>> EnsureCoverageAsync(
        int candidateId,
        int jobId,
        int resumeId,
        CancellationToken cancellationToken = default)
    {
        // ScoreAsync already reuses a fresh coverage row and upserts a missing
        // or legacy-marked one; when the job has no required skills it returns
        // Available=false and persists nothing.
        var scored = await ScoreAsync(candidateId, jobId, resumeId, includeModelPrediction: false, requirePublished: false, cancellationToken);
        return scored.Success
            ? ServiceResult<MatchScoreDto>.Ok(scored.Data!.Score)
            : ServiceResult<MatchScoreDto>.Fail(scored.ErrorType!.Value, scored.Errors);
    }

    public async Task<ServiceResult<IReadOnlyDictionary<int, double>>> GetStoredForJobsAsync(
        string? userId,
        IReadOnlyList<int> jobIds,
        CancellationToken cancellationToken = default)
    {
        var candidate = await ResolveCandidateIdAsync(userId, cancellationToken);
        if (!candidate.Success)
        {
            return ServiceResult<IReadOnlyDictionary<int, double>>.Fail(candidate.ErrorType!.Value, candidate.Errors);
        }

        var resumeId = await ResolveResumeIdAsync(candidate.Data, null, cancellationToken);
        if (resumeId is null)
        {
            return ServiceResult<IReadOnlyDictionary<int, double>>.Ok(new Dictionary<int, double>());
        }

        var ids = (jobIds ?? Array.Empty<int>()).Where(id => id > 0).Distinct().Take(200).ToList();
        if (ids.Count == 0)
        {
            return ServiceResult<IReadOnlyDictionary<int, double>>.Ok(new Dictionary<int, double>());
        }

        // Candidate-facing badges only ever surface open jobs; a job that closed
        // after its score was cached must not keep showing one.
        var nowForEligibility = timeProvider.GetUtcNow().UtcDateTime;
        var eligibleJobIds = (await dbContext.JobPostings
            .AsNoTracking()
            .Where(job => ids.Contains(job.Id) && job.Status == JobStatus.Published
                && (job.ExpiryDate == null || job.ExpiryDate > nowForEligibility))
            .Select(job => job.Id)
            .ToListAsync(cancellationToken)).ToHashSet();

        var rows = await dbContext.MatchScores
            .AsNoTracking()
            .Where(score => score.ResumeId == resumeId.Value && eligibleJobIds.Contains(score.JobPostingId))
            .Select(score => new { score.JobPostingId, score.MatchPercentage, score.AlgorithmUsed, score.CalculatedAt })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        // Only the current coverage marker is safe: a legacy model/rule row carries a
        // different meaning (or an old formula) and must never reach list badges.
        var scores = new Dictionary<int, double>();
        foreach (var row in rows)
        {
            if (IsCurrentCoverageAlgorithm(row.AlgorithmUsed))
            {
                scores[row.JobPostingId] = (double)row.MatchPercentage;
            }
        }

        // Badges must not lag behind the job detail page: recompute the rows that are
        // missing or carry a stale algorithm marker while the list is loading.
        foreach (var jobId in ids.Where(id => eligibleJobIds.Contains(id) && !scores.ContainsKey(id)))
        {
            var scored = await ScoreAsync(candidate.Data, jobId, resumeId.Value, includeModelPrediction: false, requirePublished: true, cancellationToken);
            if (scored.Success && scored.Data is { Score.Available: true } match)
            {
                scores[jobId] = match.Score.MatchPercentage;
            }
        }

        return ServiceResult<IReadOnlyDictionary<int, double>>.Ok(scores);
    }

    public async Task<ServiceResult<AdvancedMatchScoreDto>> GetAdvancedAsync(
        string? userId,
        int jobId,
        int resumeId,
        CancellationToken cancellationToken = default)
    {
        var candidate = await ResolveCandidateIdAsync(userId, cancellationToken);
        if (!candidate.Success)
        {
            return ServiceResult<AdvancedMatchScoreDto>.Fail(candidate.ErrorType!.Value, candidate.Errors);
        }

        // ponytail: the gate is here, before any breakdown is loaded, so hiding the link
        // in the UI is not the security boundary.
        if (!await premiumService.IsPremiumAsync(userId, cancellationToken))
        {
            return ServiceResult<AdvancedMatchScoreDto>.Fail(
                ServiceErrorType.Unauthorized,
                "Advanced match analysis is a Premium feature.");
        }

        var scored = await ScoreAsync(candidate.Data, jobId, resumeId, includeModelPrediction: true, requirePublished: true, cancellationToken);
        if (!scored.Success)
        {
            return ServiceResult<AdvancedMatchScoreDto>.Fail(scored.ErrorType!.Value, scored.Errors);
        }

        var match = scored.Data!;
        if (match.Features is null)
        {
            return ServiceResult<AdvancedMatchScoreDto>.Fail(
                ServiceErrorType.Validation,
                match.Score.Message ?? "A match score is not available for this job.");
        }

        var matched = match.JobSkills
            .Where(skill => match.ResumeYears.ContainsKey(skill.SkillId))
            .Select(skill => new MatchSkillDetailDto(
                skill.SkillId,
                skill.SkillName,
                skill.ImportanceWeight,
                skill.MinYears,
                match.ResumeYears[skill.SkillId]))
            .OrderByDescending(skill => skill.ImportanceWeight)
            .ThenBy(skill => skill.SkillName)
            .ToArray();

        var missing = match.JobSkills
            .Where(skill => !match.ResumeYears.ContainsKey(skill.SkillId))
            .Select(skill => new MatchSkillDetailDto(
                skill.SkillId,
                skill.SkillName,
                skill.ImportanceWeight,
                skill.MinYears,
                0))
            .OrderByDescending(skill => skill.ImportanceWeight)
            .ThenBy(skill => skill.SkillName)
            .ToArray();

        return ServiceResult<AdvancedMatchScoreDto>.Ok(new AdvancedMatchScoreDto(
            jobId,
            match.Score.ResumeId,
            match.Score.MatchPercentage,
            match.Score.AlgorithmUsed ?? CoverageAlgorithm,
            matched,
            missing,
            match.Features.ExperienceGap,
            match.Features.HasAllRequired,
            BuildHints(match, matched, missing),
            match.ModelPredictionScore,
            match.ModelVersion));
    }

    public async Task<ServiceResult<MatchTrainingResultDto>> TrainAsync(
        string? trainedByUserId,
        CancellationToken cancellationToken = default)
    {
        // Retraining replaces the serving model, so the service contract itself
        // requires a real administrator; the UI gate alone is not the boundary.
        if (string.IsNullOrWhiteSpace(trainedByUserId))
        {
            return ServiceResult<MatchTrainingResultDto>.Fail(
                ServiceErrorType.Unauthorized, "An administrator id is required to train the match model.");
        }

        var isAdmin = await dbContext.Users.AnyAsync(
            user => user.Id == trainedByUserId
                && dbContext.UserRoles.Any(userRole => userRole.UserId == user.Id
                    && dbContext.Roles.Any(role => role.Id == userRole.RoleId && role.Name == AppRoles.Admin)),
            cancellationToken);
        if (!isAdmin)
        {
            return ServiceResult<MatchTrainingResultDto>.Fail(
                ServiceErrorType.Unauthorized, "Only administrators can train the match model.");
        }

        // One retrain at a time across circuits, so promotion reads a fresh active
        // log and writes cannot leave two active logs or a file/log mismatch.
        await TrainLock.WaitAsync(cancellationToken);
        try
        {
            var rows = await LoadTrainingRowsAsync(cancellationToken);
            var positives = rows.Count(row => row.Label);
            var negatives = rows.Count - positives;
            var minimum = options.Value.MinTrainingRecords;

            if (rows.Count < minimum || positives < MinimumPerClass || negatives < MinimumPerClass)
            {
                // ponytail: an insufficient-data attempt is a result, not a training run — no
                // model or accuracy exists, so a ModelTrainingLog row would only mislead a later
                // admin screen. The weighted rule keeps serving scores.
                return ServiceResult<MatchTrainingResultDto>.Ok(new MatchTrainingResultDto(
                    Trained: false,
                    Promoted: false,
                    RecordCount: rows.Count,
                    Accuracy: null,
                    ModelPath: null,
                    Message: $"Insufficient data: {rows.Count} usable finished application(s) " +
                        $"({positives} offered, {negatives} rejected/withdrawn); " +
                        $"need at least {minimum} with {MinimumPerClass} per outcome. Weighted rule remains active."));
            }

            var (trainRows, testRows) = SplitStratified(rows);
            if (trainRows.Count == 0 || testRows.Count == 0)
            {
                // ponytail: one candidate group cannot be both trained on and held out.
                return ServiceResult<MatchTrainingResultDto>.Ok(new MatchTrainingResultDto(
                    Trained: false,
                    Promoted: false,
                    RecordCount: rows.Count,
                    Accuracy: null,
                    ModelPath: null,
                    Message: $"Insufficient hold-out data: {rows.Count} usable finished application(s) " +
                        "come from too few candidates to split by candidate. Weighted rule remains active."));
            }
            var mlContext = new MLContext(seed: SplitSeed);
            var trainData = mlContext.Data.LoadFromEnumerable(trainRows);
            var pipeline = mlContext.Transforms.Concatenate(
                    "Features",
                    nameof(MatchTrainingRow.MatchedWeightRatio),
                    nameof(MatchTrainingRow.MatchedCountRatio),
                    nameof(MatchTrainingRow.ExperienceGap),
                    nameof(MatchTrainingRow.HasAllRequired))
                .Append(mlContext.BinaryClassification.Trainers.FastTree(new FastTreeBinaryTrainer.Options
                {
                    LabelColumnName = "Label",
                    FeatureColumnName = "Features",
                    NumberOfLeaves = 20,
                    NumberOfTrees = 100,
                    MinimumExampleCountPerLeaf = 5,
                    Seed = SplitSeed
                }));

            var model = pipeline.Fit(trainData);
            var predictions = model.Transform(mlContext.Data.LoadFromEnumerable(testRows));
            var metrics = mlContext.BinaryClassification.Evaluate(predictions, labelColumnName: "Label");
            var accuracy = Math.Clamp(metrics.Accuracy, 0, 1);

            var active = await dbContext.ModelTrainingLogs
                .AsNoTracking()
                .Where(log => log.IsActive)
                .OrderByDescending(log => log.TrainedAt)
                .ThenByDescending(log => log.Id)
                .FirstOrDefaultAsync(cancellationToken);

            // A log whose file has disappeared cannot score, so its accuracy must not block a
            // recovered model.
            var activeAccuracy = active is not null && File.Exists(modelStore.ModelFilePath)
                ? active.AccuracyScore
                : (double?)null;
            // Ties keep the incumbent, and a tiny hold-out cannot replace the serving
            // model: at the data minimum the test side must still have real rows per class.
            var testEnough = testRows.Count >= MinimumTestRows
                && testRows.Count(row => row.Label) >= 2
                && testRows.Count(row => !row.Label) >= 2;
            var promote = testEnough && (activeAccuracy is null || accuracy > activeAccuracy.Value);

            var now = timeProvider.GetUtcNow().UtcDateTime;
            var trainingLog = new ModelTrainingLog
            {
                RecordCount = rows.Count,
                AccuracyScore = accuracy,
                ModelFilePath = promote ? modelStore.ModelFilePath : null,
                TrainedByUserId = trainedByUserId,
                TrainedAt = now,
                IsActive = promote,
                IsSynthetic = false
            };

            if (promote)
            {
                // File first (inside the lock), then deactivate+insert atomically so the
                // active log always describes the serving file.
                modelStore.Save(model, trainData.Schema);
                await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
                await dbContext.ModelTrainingLogs
                    .Where(log => log.IsActive)
                    .ExecuteUpdateAsync(
                        setters => setters.SetProperty(log => log.IsActive, false),
                        cancellationToken);

                // ExecuteUpdate bypasses the change tracker; detach earlier log instances so a
                // repeated run in the same circuit cannot write stale IsActive values.
                foreach (var tracked in dbContext.ChangeTracker.Entries<ModelTrainingLog>().ToList())
                {
                    tracked.State = EntityState.Detached;
                }

                dbContext.ModelTrainingLogs.Add(trainingLog);
                await dbContext.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }
            else
            {
                dbContext.ModelTrainingLogs.Add(trainingLog);
                await dbContext.SaveChangesAsync(cancellationToken);
            }

            if (adminAuditService is not null)
            {
                try
                {
                    await adminAuditService.LogAsync(
                        AuditActions.ModelTrain,
                        AuditTargetTypes.MatchModel,
                        trainingLog.Id.ToString(CultureInfo.InvariantCulture),
                        $"Trained on {rows.Count} applications; accuracy {accuracy:P1}; promoted {promote}.");
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    logger.LogWarning(exception, "Could not write the admin audit entry for match model training.");
                }
            }

            var message = promote
                ? $"Trained on {rows.Count} applications with {accuracy:P1} hold-out accuracy. Model promoted."
                : !testEnough
                    ? $"Trained on {rows.Count} applications with {accuracy:P1} hold-out accuracy, " +
                        $"but the hold-out set has only {testRows.Count} row(s); need at least {MinimumTestRows}. No model was promoted."
                    : $"Trained on {rows.Count} applications with {accuracy:P1} hold-out accuracy, " +
                        $"not above the active model's {activeAccuracy!.Value:P1}. The previous model was kept.";

            logger.LogInformation(
                "Match model training finished: rows {Rows}, accuracy {Accuracy}, promoted {Promoted}.",
                rows.Count, accuracy, promote);

            return ServiceResult<MatchTrainingResultDto>.Ok(new MatchTrainingResultDto(
                Trained: true,
                Promoted: promote,
                RecordCount: rows.Count,
                Accuracy: accuracy,
                ModelPath: promote ? modelStore.ModelFilePath : null,
                Message: message));
        }
        finally
        {
            TrainLock.Release();
        }
    }

    private async Task<ServiceResult<ScoredMatch>> ScoreAsync(
        int candidateId,
        int jobId,
        int? resumeId,
        bool includeModelPrediction,
        bool requirePublished,
        CancellationToken cancellationToken)
    {
        var resolvedResumeId = await ResolveResumeIdAsync(candidateId, resumeId, cancellationToken);
        if (resolvedResumeId is null)
        {
            return ServiceResult<ScoredMatch>.Fail(ServiceErrorType.NotFound, "Resume not found.");
        }

        var job = await dbContext.JobPostings
            .AsNoTracking()
            .Where(row => row.Id == jobId)
            .Select(row => new { row.Id, row.ExperienceRequired, row.Status, row.ExpiryDate })
            .FirstOrDefaultAsync(cancellationToken);
        if (job is null)
        {
            return ServiceResult<ScoredMatch>.Fail(ServiceErrorType.NotFound, "Job not found.");
        }

        // Candidate-facing paths never score (or persist a row for) a job that is
        // not open. The employer coverage path stays ungated for historical rows.
        if (requirePublished
            && (job.Status != JobStatus.Published
                || (job.ExpiryDate is { } expiry && expiry <= timeProvider.GetUtcNow().UtcDateTime)))
        {
            return ServiceResult<ScoredMatch>.Ok(new ScoredMatch(
                new MatchScoreDto(
                    Available: false,
                    JobPostingId: jobId,
                    ResumeId: resolvedResumeId.Value,
                    MatchPercentage: 0,
                    AlgorithmUsed: null,
                    CalculatedAt: null,
                    Message: "This job is not open for applications."),
                Features: null,
                JobSkills: [],
                ResumeYears: new Dictionary<int, int>(),
                ExperienceRequired: job.ExperienceRequired,
                ModelPredictionScore: null,
                ModelVersion: null));
        }

        var jobSkills = await dbContext.JobSkills
            .AsNoTracking()
            .Where(skill => skill.JobPostingId == jobId)
            .Select(skill => new JobSkillRow(skill.SkillId, skill.Skill.Name, skill.ImportanceWeight, skill.MinYears))
            .ToListAsync(cancellationToken);
        if (jobSkills.Count == 0)
        {
            return ServiceResult<ScoredMatch>.Ok(new ScoredMatch(
                new MatchScoreDto(
                    Available: false,
                    JobPostingId: jobId,
                    ResumeId: resolvedResumeId.Value,
                    MatchPercentage: 0,
                    AlgorithmUsed: null,
                    CalculatedAt: null,
                    Message: "No match score is available because this job does not list any required skills."),
                Features: null,
                JobSkills: jobSkills,
                ResumeYears: new Dictionary<int, int>(),
                ExperienceRequired: job.ExperienceRequired,
                ModelPredictionScore: null,
                ModelVersion: null));
        }

        var resumeYears = await dbContext.ResumeSkills
            .AsNoTracking()
            .Where(skill => skill.ResumeId == resolvedResumeId.Value)
            .ToDictionaryAsync(
                skill => skill.SkillId,
                skill => skill.YearsOfExperience,
                cancellationToken);

        var features = MatchFeatureExtractor.Extract(
            jobSkills.ToDictionary(skill => skill.SkillId, skill => skill.ImportanceWeight),
            resumeYears,
            job.ExperienceRequired,
            jobSkills.ToDictionary(skill => skill.SkillId, skill => skill.MinYears))!;

        var existing = await dbContext.MatchScores.FirstOrDefaultAsync(
            row => row.JobPostingId == jobId && row.ResumeId == resolvedResumeId.Value,
            cancellationToken);

        // The primary percentage never comes from the model: it is the weighted
        // skill coverage the UI, filters, sorting and alerts all promise.
        var percentage = Math.Clamp(features.MatchedWeightRatio * 100, 0, 100);
        var algorithm = CoverageAlgorithm;

        // The model's raw output is an optional extra for the premium breakdown
        // only; paths that discard the signal must not pay for a prediction.
        double? modelPredictionScore = null;
        string? modelVersion = null;
        if (includeModelPrediction && modelStore.ModelVersion is { } version && modelStore.TryPredict(features, out var prediction))
        {
            modelPredictionScore = Math.Clamp(prediction * 100, 0, 100);
            modelVersion = version;
        }

        var now = timeProvider.GetUtcNow().UtcDateTime;
        var fresh = existing is not null && IsCurrentCoverageAlgorithm(existing.AlgorithmUsed);
        // A cache row whose percentage no longer matches the inputs (for example
        // invalidation was skipped after a crash) must be refreshed here, so the
        // percentage never disagrees with the breakdown built from fresh data.
        if (fresh && Math.Abs(existing!.MatchPercentage - percentage) <= 1e-9)
        {
            return ServiceResult<ScoredMatch>.Ok(new ScoredMatch(
                ToDto(existing, jobId, resolvedResumeId.Value),
                features,
                jobSkills,
                resumeYears,
                job.ExperienceRequired,
                modelPredictionScore,
                modelVersion));
        }
        if (existing is null)
        {
            // ponytail: invalidation deletes with ExecuteDelete, which leaves an earlier
            // loaded row in the change tracker; detach it before re-adding the same key.
            var stale = dbContext.ChangeTracker.Entries<MatchScore>()
                .FirstOrDefault(entry => entry.Entity.JobPostingId == jobId
                    && entry.Entity.ResumeId == resolvedResumeId.Value);
            if (stale is not null)
            {
                stale.State = EntityState.Detached;
            }

            existing = new MatchScore
            {
                JobPostingId = jobId,
                ResumeId = resolvedResumeId.Value
            };
            dbContext.MatchScores.Add(existing);
        }

        existing.MatchPercentage = percentage;
        existing.AlgorithmUsed = algorithm;
        existing.CalculatedAt = now;
        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // Lost the (job, resume) insert race against a parallel scorer: the
            // composite PK rejected our row. Adopt the winner's row and refresh
            // it with the values we just computed instead of surfacing the error.
            dbContext.Entry(existing).State = EntityState.Detached;
            var winner = await dbContext.MatchScores.FirstOrDefaultAsync(
                row => row.JobPostingId == jobId && row.ResumeId == resolvedResumeId.Value,
                cancellationToken);
            if (winner is null)
            {
                throw;
            }

            winner.MatchPercentage = percentage;
            winner.AlgorithmUsed = algorithm;
            winner.CalculatedAt = now;
            await dbContext.SaveChangesAsync(cancellationToken);
            existing = winner;
        }

        return ServiceResult<ScoredMatch>.Ok(new ScoredMatch(
            ToDto(existing, jobId, resolvedResumeId.Value),
            features,
            jobSkills,
            resumeYears,
            job.ExperienceRequired,
            modelPredictionScore,
            modelVersion));
    }

    private async Task<int?> ResolveResumeIdAsync(
        int candidateId,
        int? resumeId,
        CancellationToken cancellationToken)
    {
        if (resumeId is > 0)
        {
            var owned = await dbContext.Resumes
                .AsNoTracking()
                .AnyAsync(
                    resume => resume.Id == resumeId.Value && resume.CandidateId == candidateId,
                    cancellationToken);
            return owned ? resumeId : null;
        }

        return await dbContext.Resumes
            .AsNoTracking()
            .Where(resume => resume.CandidateId == candidateId)
            .OrderByDescending(resume => resume.IsPrimary)
            .ThenByDescending(resume => resume.CreatedAt)
            .ThenByDescending(resume => resume.Id)
            .Select(resume => (int?)resume.Id)
            .FirstOrDefaultAsync(cancellationToken);
    }

    private async Task<ServiceResult<int>> ResolveCandidateIdAsync(
        string? userId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            return ServiceResult<int>.Fail(ServiceErrorType.Unauthorized, "Not signed in.");
        }

        var candidateId = await dbContext.Candidates
            .AsNoTracking()
            .Where(candidate => candidate.UserId == userId)
            .Select(candidate => (int?)candidate.Id)
            .FirstOrDefaultAsync(cancellationToken);

        return candidateId is null
            ? ServiceResult<int>.Fail(ServiceErrorType.NotFound, "Candidate profile not found.")
            : ServiceResult<int>.Ok(candidateId.Value);
    }

    private async Task<List<MatchTrainingRow>> LoadTrainingRowsAsync(CancellationToken cancellationToken)
    {
        // Synthetic demo rows, deactivated users and erased accounts (@deleted.invalid)
        // never reach training: their outcomes are not real hiring signal.
        var applications = await (
            from application in dbContext.Applications.AsNoTracking()
            join candidate in dbContext.Candidates.AsNoTracking()
                on application.CandidateId equals candidate.Id
            join user in dbContext.Users.AsNoTracking()
                on candidate.UserId equals user.Id
            where (application.CurrentStatus == ApplicationStatus.Offered
                    || application.CurrentStatus == ApplicationStatus.Rejected
                    || application.CurrentStatus == ApplicationStatus.Withdrawn)
                && application.IsSynthetic == false
                && user.IsActive
                && (user.Email == null
                    || (!user.Email.EndsWith(SyntheticEmailDomain)
                        && !user.Email.EndsWith(DeletedEmailDomain)))
            orderby application.Id
            select new TrainingApplication(
                application.Id,
                application.JobPostingId,
                application.ResumeId,
                application.CurrentStatus,
                application.CandidateId,
                application.SnapshotJson,
                application.JobSnapshotJson))
            .ToListAsync(cancellationToken);

        if (applications.Count == 0)
        {
            return new List<MatchTrainingRow>();
        }

        var applicationIds = applications.Select(application => application.Id).ToList();
        var histories = await dbContext.ApplicationStatusHistories
            .AsNoTracking()
            .Where(history => applicationIds.Contains(history.ApplicationId))
            .Select(history => new
            {
                history.ApplicationId,
                history.Notes,
                history.ChangedAt,
                history.Id
            })
            .ToListAsync(cancellationToken);

        var latestNoteByApplication = histories
            .GroupBy(history => history.ApplicationId)
            .ToDictionary(
                group => group.Key,
                group => group
                    .OrderByDescending(history => history.ChangedAt)
                    .ThenByDescending(history => history.Id)
                    .First()
                    .Notes);

        // Auto-rejection on job closure is not a hiring decision, so those rows must not
        // teach the model that closure means "rejected".
        var eligible = applications
            .Where(application => !(application.Status == ApplicationStatus.Rejected
                && latestNoteByApplication.TryGetValue(application.Id, out var note)
                && ApplicationHistoryNotes.IsAutoRejection(note)))
            .ToList();

        if (eligible.Count == 0)
        {
            return new List<MatchTrainingRow>();
        }

        var rows = new List<MatchTrainingRow>(eligible.Count);
        foreach (var application in eligible)
        {
            // Features come only from the apply-time snapshots. Rows frozen before
            // snapshots existed (or scrubbed by erasure) are left out rather than
            // rebuilt from skills edited after the outcome was decided.
            if (string.IsNullOrWhiteSpace(application.SnapshotJson)
                || string.IsNullOrWhiteSpace(application.JobSnapshotJson))
            {
                continue;
            }

            ResumeSnapshot? resumeSnapshot;
            JobSnapshot? jobSnapshot;
            try
            {
                resumeSnapshot = JsonSerializer.Deserialize<ResumeSnapshot>(application.SnapshotJson);
                jobSnapshot = JsonSerializer.Deserialize<JobSnapshot>(application.JobSnapshotJson);
            }
            catch (JsonException)
            {
                continue;
            }

            if (resumeSnapshot is null || jobSnapshot is null)
            {
                continue;
            }

            var resumeYears = resumeSnapshot.Skills
                .GroupBy(skill => skill.SkillId)
                .ToDictionary(group => group.Key, group => group.First().YearsOfExperience);
            var jobSkills = jobSnapshot.Skills
                .GroupBy(skill => skill.SkillId)
                .ToDictionary(group => group.Key, group => group.First());
            var features = MatchFeatureExtractor.Extract(
                jobSkills.ToDictionary(pair => pair.Key, pair => pair.Value.ImportanceWeight),
                resumeYears,
                jobSnapshot.ExperienceRequired,
                jobSkills.ToDictionary(pair => pair.Key, pair => pair.Value.MinYears));
            if (features is null)
            {
                continue;
            }

            rows.Add(new MatchTrainingRow
            {
                Label = application.Status == ApplicationStatus.Offered,
                MatchedWeightRatio = (float)features.MatchedWeightRatio,
                MatchedCountRatio = (float)features.MatchedCountRatio,
                ExperienceGap = (float)features.ExperienceGap,
                HasAllRequired = features.HasAllRequired ? 1f : 0f,
                GroupId = application.CandidateId
            });
        }

        return rows;
    }

    internal static (List<MatchTrainingRow> Train, List<MatchTrainingRow> Test) SplitStratified(
        IReadOnlyList<MatchTrainingRow> rows)
    {
        var random = new Random(SplitSeed);

        // Group-aware split: every application of one candidate lands on one side
        // only, so the hold-out never contains people the model trained on.
        // ponytail: rows without a group id are treated as one-row groups.
        var groups = rows
            .Select((row, index) => (Row: row, Index: index))
            .GroupBy(item => item.Row.GroupId > 0 ? item.Row.GroupId : -item.Index - 1)
            .Select(group => group.Select(item => item.Row).ToList())
            .ToList();
        for (var index = groups.Count - 1; index > 0; index--)
        {
            var swap = random.Next(index + 1);
            (groups[index], groups[swap]) = (groups[swap], groups[index]);
        }

        var needPos = (int)Math.Round(rows.Count(row => row.Label) * TestFraction, MidpointRounding.AwayFromZero);
        var needNeg = (int)Math.Round(rows.Count(row => !row.Label) * TestFraction, MidpointRounding.AwayFromZero);
        var targetTest = Math.Max(1, (int)Math.Round(rows.Count * TestFraction, MidpointRounding.AwayFromZero));

        var testGroups = new List<List<MatchTrainingRow>>();
        var trainGroups = new List<List<MatchTrainingRow>>(groups);
        var testPos = 0;
        var testNeg = 0;
        foreach (var group in groups.ToList())
        {
            var pos = group.Count(row => row.Label);
            var neg = group.Count - pos;
            var before = Math.Abs(testPos - needPos) + Math.Abs(testNeg - needNeg);
            var after = Math.Abs(testPos + pos - needPos) + Math.Abs(testNeg + neg - needNeg);
            if (after < before)
            {
                trainGroups.Remove(group);
                testGroups.Add(group);
                testPos += pos;
                testNeg += neg;
            }
        }

        while (testGroups.SelectMany(group => group).Count() < targetTest && trainGroups.Count > 1)
        {
            var group = trainGroups[0];
            trainGroups.RemoveAt(0);
            testGroups.Add(group);
        }

        // Keep both classes present on both sides when the data allows it.
        static bool MoveSmallestGroupWithLabel(
            List<List<MatchTrainingRow>> from,
            List<List<MatchTrainingRow>> to,
            bool label)
        {
            var candidate = from
                .Where(group => group.Any(row => row.Label == label))
                .OrderBy(group => group.Count)
                .FirstOrDefault();
            if (candidate is null
                || !from.Where(group => !ReferenceEquals(group, candidate))
                    .Any(group => group.Any(row => row.Label == label)))
            {
                return false;
            }

            from.Remove(candidate);
            to.Add(candidate);
            return true;
        }

        if (rows.Any(row => row.Label) && rows.Any(row => !row.Label))
        {
            if (!testGroups.SelectMany(group => group).Any(row => row.Label))
            {
                MoveSmallestGroupWithLabel(trainGroups, testGroups, true);
            }

            if (!testGroups.SelectMany(group => group).Any(row => !row.Label))
            {
                MoveSmallestGroupWithLabel(trainGroups, testGroups, false);
            }

            if (!trainGroups.SelectMany(group => group).Any(row => row.Label))
            {
                MoveSmallestGroupWithLabel(testGroups, trainGroups, true);
            }

            if (!trainGroups.SelectMany(group => group).Any(row => !row.Label))
            {
                MoveSmallestGroupWithLabel(testGroups, trainGroups, false);
            }
        }

        return (
            trainGroups.SelectMany(group => group).ToList(),
            testGroups.SelectMany(group => group).ToList());
    }

    private static MatchScoreDto ToDto(MatchScore score, int jobId, int resumeId) =>
        new(
            Available: true,
            JobPostingId: jobId,
            ResumeId: resumeId,
            MatchPercentage: score.MatchPercentage,
            AlgorithmUsed: score.AlgorithmUsed,
            CalculatedAt: score.CalculatedAt,
            Message: null);

    private static IReadOnlyList<string> BuildHints(
        ScoredMatch match,
        IReadOnlyList<MatchSkillDetailDto> matched,
        IReadOnlyList<MatchSkillDetailDto> missing)
    {
        var hints = new List<string>();
        if (missing.Count > 0)
        {
            var names = string.Join(", ", missing.Select(skill => skill.SkillName));
            hints.Add($"Add {names} to your CV — the employer lists these as required skills.");
        }

        var shortSkills = matched
            .Where(skill => skill.MinYears > 0 && skill.ResumeYears < skill.MinYears)
            .Select(skill => $"{skill.SkillName} ({skill.ResumeYears}/{skill.MinYears} y)")
            .ToArray();
        if (shortSkills.Length > 0)
        {
            hints.Add(
                $"These skills are below the posting's years: {string.Join(", ", shortSkills)}. " +
                "Add hands-on experience to earn their full weight.");
        }

        var experienceGap = match.Features!.ExperienceGap;
        if (experienceGap < 0)
        {
            var resumeYears = Math.Max(0, experienceGap + match.ExperienceRequired);
            hints.Add(
                $"This role asks for {match.ExperienceRequired} year(s) of experience and your CV lists " +
                $"{resumeYears:0.#}. Highlight relevant projects or responsibilities that close the gap.");
        }

        if (missing.Count == 0 && shortSkills.Length == 0 && experienceGap >= 0)
        {
            hints.Add("Your CV covers every required skill and the requested experience. " +
                "Use your cover letter to show measurable results.");
        }
        else if (matched.Count > 0)
        {
            hints.Add("Lead with your strongest matched skills in the first lines of your CV summary.");
        }

        return hints;
    }

    private sealed record JobSkillRow(int SkillId, string SkillName, double ImportanceWeight, int MinYears);

    private sealed record TrainingApplication(
        int Id,
        int JobPostingId,
        int ResumeId,
        ApplicationStatus Status,
        int CandidateId,
        string? SnapshotJson,
        string? JobSnapshotJson);

    private sealed record ScoredMatch(
        MatchScoreDto Score,
        MatchFeatures? Features,
        IReadOnlyList<JobSkillRow> JobSkills,
        IReadOnlyDictionary<int, int> ResumeYears,
        int ExperienceRequired,
        double? ModelPredictionScore,
        string? ModelVersion);
}
