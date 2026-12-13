using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using hotjob.Data;
using hotjob.DTOs.ML;
using hotjob.Models;
using hotjob.Models.Admin;
using hotjob.Models.Application;
using hotjob.Models.Job;
using hotjob.Models.ML;
using hotjob.Services.Billing;
using hotjob.Services.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.ML;
using Microsoft.ML.Trainers.FastTree;
using MySqlConnector;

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
    ILogger<MatchScoreService> logger) : IMatchScoreService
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
    private const string TrainingLockName = "hotjob_match_model_training";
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
        // A current-marker row is trusted only when its percentage still matches a
        // fresh bulk computation; diverged rows fall through to ScoreAsync below,
        // which refreshes them exactly like the detail page does.
        var scores = new Dictionary<int, double>();
        var currentRows = rows
            .Where(row => IsCurrentCoverageAlgorithm(row.AlgorithmUsed))
            .ToList();
        if (currentRows.Count > 0)
        {
            var eligibleIds = eligibleJobIds.ToList();
            var experienceByJob = await dbContext.JobPostings
                .AsNoTracking()
                .Where(job => eligibleIds.Contains(job.Id))
                .Select(job => new { job.Id, job.ExperienceRequired })
                .ToListAsync(cancellationToken);
            var skillsByJob = (await dbContext.JobSkills
                .AsNoTracking()
                .Where(skill => eligibleIds.Contains(skill.JobPostingId))
                .Select(skill => new { skill.JobPostingId, skill.SkillId, skill.ImportanceWeight, skill.MinYears })
                .ToListAsync(cancellationToken))
                .GroupBy(skill => skill.JobPostingId)
                .ToDictionary(
                    group => group.Key,
                    group => group.ToDictionary(skill => skill.SkillId, skill => (skill.ImportanceWeight, skill.MinYears)));
            var resumeYears = await dbContext.ResumeSkills
                .AsNoTracking()
                .Where(skill => skill.ResumeId == resumeId.Value)
                .ToDictionaryAsync(skill => skill.SkillId, skill => skill.YearsOfExperience, cancellationToken);
            var experienceMap = experienceByJob.ToDictionary(job => job.Id, job => job.ExperienceRequired);

            foreach (var row in currentRows)
            {
                if (!experienceMap.TryGetValue(row.JobPostingId, out var experienceRequired)
                    || !skillsByJob.TryGetValue(row.JobPostingId, out var jobSkills))
                {
                    continue;
                }

                var features = MatchFeatureExtractor.Extract(
                    jobSkills.ToDictionary(pair => pair.Key, pair => pair.Value.ImportanceWeight),
                    resumeYears,
                    experienceRequired,
                    jobSkills.ToDictionary(pair => pair.Key, pair => pair.Value.MinYears));
                if (features is null)
                {
                    continue;
                }

                var freshPercentage = Math.Clamp(features.MatchedWeightRatio * 100, 0, 100);
                if (Math.Abs((double)row.MatchPercentage - freshPercentage) <= 1e-9)
                {
                    scores[row.JobPostingId] = (double)row.MatchPercentage;
                }
            }
        }

        // Badges must not lag behind the job detail page: recompute the rows that are
        // missing, diverged or carry a stale algorithm marker while the list is loading.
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
        CancellationToken cancellationToken = default) =>
        await TrainAsyncCore(trainedByUserId, forcePromote: false, cancellationToken);

    /// <summary>
    /// Force-promote overload used only after erasure (same assembly): a clean
    /// retrain replaces the serving model regardless of the accuracy bar, and
    /// any failure to retrain retires the previous model instead of leaving it serving.
    /// </summary>
    internal async Task<ServiceResult<MatchTrainingResultDto>> TrainAsync(
        string? trainedByUserId,
        bool forcePromote,
        CancellationToken cancellationToken = default) =>
        await TrainAsyncCore(trainedByUserId, forcePromote, cancellationToken);

    private async Task<ServiceResult<MatchTrainingResultDto>> TrainAsyncCore(
        string? trainedByUserId,
        bool forcePromote,
        CancellationToken cancellationToken)
    {
        // Retraining replaces the serving model, so the service contract itself
        // requires a real, active administrator; the UI gate alone is not the boundary.
        if (string.IsNullOrWhiteSpace(trainedByUserId))
        {
            return ServiceResult<MatchTrainingResultDto>.Fail(
                ServiceErrorType.Unauthorized, "An administrator id is required to train the match model.");
        }

        var admin = await dbContext.Users
            .Where(user => user.Id == trainedByUserId && user.IsActive
                && dbContext.UserRoles.Any(userRole => userRole.UserId == user.Id
                    && dbContext.Roles.Any(role => role.Id == userRole.RoleId && role.Name == AppRoles.Admin)))
            .Select(user => new { user.Id, user.Email })
            .FirstOrDefaultAsync(cancellationToken);
        if (admin is null)
        {
            if (forcePromote)
            {
                // Erasure must not leave the old model serving even when the caller
                // no longer validates as an active administrator.
                await TryRetireAfterForceFailureAsync(
                    trainedByUserId, trainedByUserId,
                    "Erasure retrain caller is not an active administrator; previous model retired.",
                    cancellationToken);
            }

            return ServiceResult<MatchTrainingResultDto>.Fail(
                ServiceErrorType.Unauthorized, "Only administrators can train the match model.");
        }

        await TrainLock.WaitAsync(cancellationToken);
        TrainingLockHandle? trainingLock = null;
        IDbContextTransaction? activationTransaction = null;
        try
        {
            // Cross-process lock FIRST, before reconcile/load/fit: another process
            // cannot quarantine this run's just-saved file mid-promotion. On MySQL
            // the lock is a dedicated GET_LOCK connection and the serializable
            // transaction below is begun only around the activation writes, so no
            // DB transaction is held across the CPU fit. On other providers the
            // handle carries a serializable transaction held for the whole core.
            // Force (erasure) retrains wait indefinitely instead of timing out:
            // a concurrent trainer that loaded pre-erasure rows must finish (and
            // commit or fail) before this run loads clean rows under the lock.
            trainingLock = await AcquireTrainingLockAsync(cancellationToken, waitIndefinitely: forcePromote);
            if (trainingLock is null)
            {
                return ServiceResult<MatchTrainingResultDto>.Fail(
                    ServiceErrorType.Conflict,
                    "Another match-model training run is already in progress. Please try again shortly.");
            }

            await ReconcileModelFileCoreAsync(
                admin.Id, admin.Email ?? admin.Id,
                "Pre-train reconciliation retired untrusted match model state.",
                cancellationToken);

            var rows = await LoadTrainingRowsAsync(cancellationToken);
            var positives = rows.Count(row => row.Label);
            var negatives = rows.Count - positives;
            var minimum = options.Value.MinTrainingRecords;

            if (rows.Count < minimum || positives < MinimumPerClass || negatives < MinimumPerClass)
            {
                if (forcePromote)
                {
                    await RetireActiveModelAsync(
                        admin.Id, admin.Email ?? admin.Id,
                        "Erasure retrain has too little remaining data; previous model retired.",
                        trainingLock, activationTransaction, cancellationToken);
                }

                await CommitTrainingLockAsync(trainingLock, cancellationToken);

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
            var trainPositives = trainRows.Count(row => row.Label);
            var testPositives = testRows.Count(row => row.Label);
            if (trainRows.Count == 0 || testRows.Count == 0
                || trainPositives == 0 || trainPositives == trainRows.Count
                || testPositives == 0 || testPositives == testRows.Count)
            {
                if (forcePromote)
                {
                    await RetireActiveModelAsync(
                        admin.Id, admin.Email ?? admin.Id,
                        "Erasure retrain cannot split remaining data by candidate; previous model retired.",
                        trainingLock, activationTransaction, cancellationToken);
                }

                await CommitTrainingLockAsync(trainingLock, cancellationToken);

                // ponytail: grouped candidates can leave one side single-class; fitting
                // FastTree on that would throw instead of reporting unusable data.
                return ServiceResult<MatchTrainingResultDto>.Ok(new MatchTrainingResultDto(
                    Trained: false,
                    Promoted: false,
                    RecordCount: rows.Count,
                    Accuracy: null,
                    ModelPath: null,
                    Message: $"Insufficient hold-out data: {rows.Count} usable finished application(s) " +
                        "cannot be split by candidate into train and hold-out sets that both contain offered and rejected/withdrawn outcomes. Weighted rule remains active."));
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

            // Activation transaction begins only now (MySQL path): the active-log
            // read and activation writes below are its whole lifetime.
            activationTransaction = trainingLock.Transaction
                ?? await BeginTrainingTransactionAsync(cancellationToken);
            if (activationTransaction is null)
            {
                if (forcePromote)
                {
                    await RetireActiveModelAsync(
                        admin.Id, admin.Email ?? admin.Id,
                        "Erasure retrain could not start its activation transaction; previous model retired.",
                        trainingLock, activationTransaction, cancellationToken);
                }

                return ServiceResult<MatchTrainingResultDto>.Fail(
                    ServiceErrorType.Conflict,
                    "Another match-model training run is already in progress. Please try again shortly.");
            }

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
            var cleanWin = activeAccuracy is null || accuracy > activeAccuracy.Value;
            var promote = forcePromote || (testEnough && cleanWin);

            var now = timeProvider.GetUtcNow().UtcDateTime;
            string? modelFileHash = null;
            if (promote)
            {
                // File first (temp + atomic replace inside the store), still under
                // the cross-process lock; the log commits in the activation
                // transaction. A crash between the two is reconciled next run.
                modelStore.Save(model, trainData.Schema);
                modelFileHash = ComputeModelFileHash(modelStore.ModelFilePath);
                // TrainedAt must not precede the file it describes, or reconciliation
                // would read the pair as an orphan mismatch.
                var fileTime = File.GetLastWriteTimeUtc(modelStore.ModelFilePath);
                if (fileTime > now)
                {
                    now = fileTime;
                }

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
            }

            var trainingLog = new ModelTrainingLog
            {
                RecordCount = rows.Count,
                AccuracyScore = accuracy,
                ModelFilePath = promote ? modelStore.ModelFilePath : null,
                TrainedByUserId = trainedByUserId,
                TrainedAt = now,
                IsActive = promote,
                IsSynthetic = false,
                IsTrusted = true,
                ModelFileHash = modelFileHash
            };
            dbContext.ModelTrainingLogs.Add(trainingLog);
            await dbContext.SaveChangesAsync(cancellationToken);

            // Explicit-identity audit in the same transaction: the entry names the
            // validated administrator above (never an ambient principal), and a
            // committed training log without its audit entry cannot happen.
            dbContext.AdminAuditLogs.Add(new AdminAuditLog
            {
                AdminUserId = admin.Id,
                AdminEmail = admin.Email ?? admin.Id,
                Action = AuditActions.ModelTrain,
                TargetType = AuditTargetTypes.MatchModel,
                TargetId = trainingLog.Id.ToString(CultureInfo.InvariantCulture),
                Detail = $"Trained on {rows.Count} applications; accuracy {accuracy:P1}; promoted {promote}."
            });
            await dbContext.SaveChangesAsync(cancellationToken);
            await activationTransaction.CommitAsync(cancellationToken);
            trainingLock.MarkCommitted(activationTransaction);

            var message = promote
                ? cleanWin
                    ? $"Trained on {rows.Count} applications with {accuracy:P1} hold-out accuracy. Model promoted."
                    : $"Trained on {rows.Count} applications with {accuracy:P1} hold-out accuracy. Model promoted to retire the previous model."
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
        catch (Exception exception) when (forcePromote && exception is not OperationCanceledException)
        {
            // Any force-retrain failure (load, fit, activation) must not leave the
            // erased-trained model serving: retire it under the locks still held.
            logger.LogWarning(exception, "Force retrain failed; retiring the previously active match model.");
            // The failed SaveChanges may have left its inserts pending in the
            // tracker; retiring must not re-insert and commit them.
            DetachPendingTrainingEntries();
            try
            {
                await RetireActiveModelAsync(
                    admin.Id, admin.Email ?? admin.Id,
                    "Erasure retrain failed; previous model retired.",
                    trainingLock, activationTransaction, cancellationToken);
            }
            catch (Exception retireException) when (retireException is not OperationCanceledException)
            {
                logger.LogCritical(retireException, "Could not retire the match model after a failed erasure retrain.");
            }

            return ServiceResult<MatchTrainingResultDto>.Fail(
                ServiceErrorType.Conflict,
                "Match model retrain failed; the previous model was retired.");
        }
        finally
        {
            // Each dispose is guarded: a throw here must never skip the later
            // lock release or strand the static TrainLock for the process life.
            try
            {
                if (activationTransaction is not null
                    && !ReferenceEquals(activationTransaction, trainingLock?.Transaction))
                {
                    await activationTransaction.DisposeAsync();
                }
            }
            catch (Exception disposeException)
            {
                logger.LogWarning(disposeException, "Could not dispose the match-model activation transaction.");
            }

            try
            {
                if (trainingLock is not null)
                {
                    await trainingLock.DisposeAsync();
                }
            }
            catch (Exception disposeException)
            {
                logger.LogWarning(disposeException, "Could not release the match-model training lock.");
            }

            TrainLock.Release();
        }
    }

    /// <summary>
    /// Retires serving state that cannot be trusted: legacy active logs written
    /// before snapshot training (they may be synthetic-trained with a perfect
    /// recorded accuracy), duplicate active logs, or an orphan model file whose
    /// replacing run never committed a log. Quarantined files are moved aside
    /// by the store, never deleted. Runs at startup and before each retrain.
    /// </summary>
    public async Task ReconcileModelFileAsync(CancellationToken cancellationToken = default)
    {
        // Startup and other bare callers must take the same locks as retraining:
        // without them a starting process could run between another process's
        // modelStore.Save and its activation commit, hash-mismatch-deactivating
        // the predecessor log and quarantining the fresh file. TrainAsyncCore
        // already holds both locks and calls the core directly.
        await TrainLock.WaitAsync(cancellationToken);
        TrainingLockHandle? trainingLock = null;
        try
        {
            trainingLock = await AcquireTrainingLockAsync(cancellationToken, waitIndefinitely: true);
            if (trainingLock is null)
            {
                logger.LogWarning("Could not reconcile the match model file: training lock is held by another run.");
                return;
            }

            await ReconcileModelFileCoreAsync(
                "system", "system",
                "Startup reconciliation retired untrusted match model state.",
                cancellationToken);
            await CommitTrainingLockAsync(trainingLock, cancellationToken);
        }
        finally
        {
            try
            {
                if (trainingLock is not null)
                {
                    await trainingLock.DisposeAsync();
                }
            }
            catch (Exception disposeException)
            {
                logger.LogWarning(disposeException, "Could not release the match-model training lock.");
            }

            TrainLock.Release();
        }
    }

    // Locked core: callers hold TrainLock + the training lock (public wrapper
    // above, or TrainAsyncCore). Retires serving state that cannot be trusted,
    // including a trusted active log whose model file is missing, and writes
    // the Model.Retire audit row in the same save as the deactivation.
    private async Task ReconcileModelFileCoreAsync(
        string actingAdminId,
        string actingAdminEmail,
        string reason,
        CancellationToken cancellationToken)
    {
        var activeLogs = await dbContext.ModelTrainingLogs
            .Where(log => log.IsActive)
            .ToListAsync(cancellationToken);
        var fileExists = File.Exists(modelStore.ModelFilePath);
        var isOrphan = (activeLogs.Count == 0 && fileExists)
            || activeLogs.Count > 1
            || activeLogs.Any(log => !log.IsTrusted)
            || (activeLogs.Count == 1 && fileExists && IsModelFileMismatch(activeLogs[0]))
            || (activeLogs.Count > 0 && !fileExists);
        if (!isOrphan)
        {
            return;
        }

        foreach (var log in activeLogs)
        {
            log.IsActive = false;
        }

        if (activeLogs.Count > 0)
        {
            dbContext.AdminAuditLogs.Add(new AdminAuditLog
            {
                AdminUserId = actingAdminId,
                AdminEmail = actingAdminEmail,
                Action = AuditActions.ModelRetire,
                TargetType = AuditTargetTypes.MatchModel,
                TargetId = "active",
                Detail = reason
            });
        }

        await dbContext.SaveChangesAsync(cancellationToken);
        foreach (var tracked in dbContext.ChangeTracker.Entries<ModelTrainingLog>().ToList())
        {
            tracked.State = EntityState.Detached;
        }

        modelStore.RetireServingModel();
        logger.LogWarning(
            "Retired untrusted match model state: {ActiveCount} active log(s) deactivated, serving file quarantined.",
            activeLogs.Count);
    }

    // Detaches not-yet-saved training/audit inserts so a following retire save
    // cannot re-insert (and commit) rows from the failed attempt.
    private void DetachPendingTrainingEntries()
    {
        DetachAdded<ModelTrainingLog>();
        DetachAdded<AdminAuditLog>();

        void DetachAdded<TEntity>() where TEntity : class
        {
            foreach (var entry in dbContext.ChangeTracker.Entries<TEntity>()
                         .Where(entry => entry.State == EntityState.Added)
                         .ToList())
            {
                entry.State = EntityState.Detached;
            }
        }
    }

    // Deactivates the active log(s), writes an explicit-identity retire audit row
    // in the same transaction that commits the deactivation, then quarantines the
    // serving file. Commits the transaction it used (its own, the held training
    // transaction, or the activation transaction).
    private async Task RetireActiveModelAsync(
        string actingAdminId,
        string actingAdminEmail,
        string reason,
        TrainingLockHandle? trainingLock,
        IDbContextTransaction? activationTransaction,
        CancellationToken cancellationToken)
    {
        var ownTransaction = false;
        var transaction = trainingLock?.Transaction ?? activationTransaction;
        if (transaction is null)
        {
            transaction = await BeginTrainingTransactionAsync(cancellationToken);
            ownTransaction = transaction is not null;
        }

        try
        {
            var activeLogs = await dbContext.ModelTrainingLogs
                .Where(log => log.IsActive)
                .ToListAsync(cancellationToken);
            foreach (var log in activeLogs)
            {
                log.IsActive = false;
            }

            await dbContext.SaveChangesAsync(cancellationToken);
            foreach (var tracked in dbContext.ChangeTracker.Entries<ModelTrainingLog>().ToList())
            {
                tracked.State = EntityState.Detached;
            }

            dbContext.AdminAuditLogs.Add(new AdminAuditLog
            {
                AdminUserId = actingAdminId,
                AdminEmail = actingAdminEmail,
                Action = AuditActions.ModelRetire,
                TargetType = AuditTargetTypes.MatchModel,
                TargetId = "active",
                Detail = reason
            });
            await dbContext.SaveChangesAsync(cancellationToken);

            if (transaction is not null)
            {
                await transaction.CommitAsync(cancellationToken);
                trainingLock?.MarkCommitted(transaction);
            }

            modelStore.RetireServingModel();
            logger.LogWarning(
                "Retired active match model ({ActiveCount} log(s)): {Reason}",
                activeLogs.Count, reason);
        }
        finally
        {
            try
            {
                if (ownTransaction && transaction is not null)
                {
                    await transaction.DisposeAsync();
                }
            }
            catch (Exception disposeException)
            {
                logger.LogWarning(disposeException, "Could not dispose the match-model retire transaction.");
            }
        }
    }

    // Retire path for a force retrain whose caller did not validate as an active
    // admin: takes the same locks, then retires. Best-effort by design (the caller
    // still gets the unauthorized failure); every outcome is logged.
    private async Task TryRetireAfterForceFailureAsync(
        string actingId,
        string actingEmail,
        string reason,
        CancellationToken cancellationToken)
    {
        await TrainLock.WaitAsync(cancellationToken);
        TrainingLockHandle? trainingLock = null;
        try
        {
            // Erasure retirement waits indefinitely: returning while another
            // trainer still holds the lock can let that trainer commit a model
            // trained on the erased candidate after erasure already succeeded.
            trainingLock = await AcquireTrainingLockAsync(cancellationToken, waitIndefinitely: true);
            if (trainingLock is null)
            {
                logger.LogWarning(
                    "Could not retire the match model after a failed erasure retrain: training lock is held by another run.");
                return;
            }

            await RetireActiveModelAsync(actingId, actingEmail, reason, trainingLock, null, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogCritical(exception, "Could not retire the match model after a failed erasure retrain.");
        }
        finally
        {
            try
            {
                if (trainingLock is not null)
                {
                    await trainingLock.DisposeAsync();
                }
            }
            catch (Exception disposeException)
            {
                logger.LogWarning(disposeException, "Could not release the match-model training lock.");
            }

            TrainLock.Release();
        }
    }

    private bool IsMySqlProvider =>
        dbContext.Database.ProviderName?.Contains("MySql", StringComparison.OrdinalIgnoreCase) == true;

    // Cross-process training lock. MySQL: a dedicated connection holding GET_LOCK
    // (server-global, session-scoped), released on dispose. Other providers: a
    // serializable EF transaction held by the returned handle.
    // waitIndefinitely retries the 60s GET_LOCK until the other run finishes
    // (force/erasure paths must not return while a pre-erasure trainer can
    // still commit). Cancellation still applies via the token.
    private async Task<TrainingLockHandle?> AcquireTrainingLockAsync(
        CancellationToken cancellationToken,
        bool waitIndefinitely = false)
    {
        if (IsMySqlProvider)
        {
            var connectionString = dbContext.Database.GetConnectionString();
            if (!string.IsNullOrEmpty(connectionString))
            {
                var connection = new MySqlConnection(connectionString);
                try
                {
                    await connection.OpenAsync(cancellationToken);
                    while (true)
                    {
                        await using var command = connection.CreateCommand();
                        command.CommandText = "SELECT GET_LOCK(@lockName, 60)";
                        var parameter = command.CreateParameter();
                        parameter.ParameterName = "@lockName";
                        parameter.Value = TrainingLockName;
                        command.Parameters.Add(parameter);
                        var result = await command.ExecuteScalarAsync(cancellationToken);
                        if (result is not null && Convert.ToInt64(result) == 1)
                        {
                            return new TrainingLockHandle(null, connection);
                        }

                        if (!waitIndefinitely)
                        {
                            break;
                        }

                        await Task.Delay(250, cancellationToken);
                    }

                    await connection.DisposeAsync();
                    return null;
                }
                catch
                {
                    await connection.DisposeAsync();
                    throw;
                }
            }
        }

        var transaction = await BeginTrainingTransactionAsync(cancellationToken, waitIndefinitely);
        return transaction is null ? null : new TrainingLockHandle(transaction, null);
    }

    private static async Task CommitTrainingLockAsync(
        TrainingLockHandle trainingLock,
        CancellationToken cancellationToken)
    {
        if (trainingLock.Transaction is { } transaction && !trainingLock.Committed)
        {
            await transaction.CommitAsync(cancellationToken);
            trainingLock.MarkCommitted(transaction);
        }
    }

    private async Task<IDbContextTransaction?> BeginTrainingTransactionAsync(
        CancellationToken cancellationToken,
        bool waitIndefinitely = false)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await dbContext.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                if (!IsLockContention(exception))
                {
                    throw;
                }

                if (attempt >= 20 && !waitIndefinitely)
                {
                    logger.LogWarning(exception, "Could not acquire the match-model training transaction after retries.");
                    return null;
                }

                await Task.Delay(
                    TimeSpan.FromMilliseconds(Math.Min(200 * (attempt + 1), 2000)),
                    cancellationToken);
            }
        }
    }

    private static bool IsLockContention(Exception exception)
    {
        var text = exception.ToString();
        return text.Contains("locked", StringComparison.OrdinalIgnoreCase)
            || text.Contains("busy", StringComparison.OrdinalIgnoreCase)
            || text.Contains("deadlock", StringComparison.OrdinalIgnoreCase);
    }

    private bool IsModelFileMismatch(ModelTrainingLog activeLog)
    {
        var path = modelStore.ModelFilePath;
        if (!string.IsNullOrEmpty(activeLog.ModelFileHash))
        {
            // Content match: a copied file with fresh timestamps still belongs to
            // this log; only changed bytes are an orphan.
            return !string.Equals(
                ComputeModelFileHash(path), activeLog.ModelFileHash, StringComparison.OrdinalIgnoreCase);
        }

        // Logs written before hashes existed: TrainedAt is set from the file time
        // at promotion, so only a small grace is needed for clock granularity.
        return File.GetLastWriteTimeUtc(path) > activeLog.TrainedAt.AddSeconds(2);
    }

    private static string ComputeModelFileHash(string path) =>
        Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();

    private sealed class TrainingLockHandle(
        IDbContextTransaction? transaction,
        MySqlConnection? connection) : IAsyncDisposable
    {
        public IDbContextTransaction? Transaction { get; } = transaction;

        public bool Committed { get; private set; }

        public void MarkCommitted(IDbContextTransaction committedTransaction)
        {
            if (ReferenceEquals(committedTransaction, Transaction))
            {
                Committed = true;
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (connection is not null)
            {
                try
                {
                    await using var command = connection.CreateCommand();
                    command.CommandText = "SELECT RELEASE_LOCK(@lockName)";
                    var parameter = command.CreateParameter();
                    parameter.ParameterName = "@lockName";
                    parameter.Value = TrainingLockName;
                    command.Parameters.Add(parameter);
                    await command.ExecuteScalarAsync();
                }
                catch (Exception)
                {
                    // ponytail: closing the session releases the lock anyway.
                }

                await connection.DisposeAsync();
            }

            if (transaction is not null)
            {
                await transaction.DisposeAsync();
            }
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
        // Bounded recovery for the (job, resume) insert race: only a duplicate-key
        // failure is retried (adopt the winner row, or recreate it if invalidation
        // deleted the winner meanwhile). Any other failure becomes a generic
        // failure; EF exception text never reaches callers from here.
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await dbContext.SaveChangesAsync(cancellationToken);
                break;
            }
            catch (DbUpdateException exception)
            {
                // Detach the failed insert before returning: leaving it Added poisons
                // every later SaveChanges on this shared context (job-alert fan-out).
                // A tracked update stays tracked but returns to its persisted state so the
                // failed values are not written by a later unrelated SaveChanges.
                var failedEntry = dbContext.Entry(existing);
                failedEntry.State = failedEntry.State == EntityState.Added
                    ? EntityState.Detached
                    : EntityState.Unchanged;
                if (!IsDuplicateKeyFailure(exception) || attempt >= 2)
                {
                    // Retryable: the alert sweep retries this job a bounded number of
                    // times, then dead-letters it so the batch cannot starve.
                    return ServiceResult<ScoredMatch>.Fail(
                        ServiceErrorType.Conflict,
                        "Your match score could not be calculated right now. Please try again.");
                }

                var winner = await dbContext.MatchScores.FirstOrDefaultAsync(
                    row => row.JobPostingId == jobId && row.ResumeId == resolvedResumeId.Value,
                    cancellationToken);
                if (winner is null)
                {
                    existing = new MatchScore
                    {
                        JobPostingId = jobId,
                        ResumeId = resolvedResumeId.Value
                    };
                    dbContext.MatchScores.Add(existing);
                }
                else
                {
                    existing = winner;
                }

                existing.MatchPercentage = percentage;
                existing.AlgorithmUsed = algorithm;
                existing.CalculatedAt = now;
            }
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
                && application.SnapshotJson != null
                && application.JobSnapshotJson != null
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

            // Valid JSON can still omit a list (null Skills); that row is unusable.
            if (resumeSnapshot is null || jobSnapshot is null
                || resumeSnapshot.Skills is null || jobSnapshot.Skills is null)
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

    // MySQL reports error 1062 "Duplicate entry"; SQLite reports "UNIQUE constraint failed".
    private static bool IsDuplicateKeyFailure(DbUpdateException exception)
    {
        var text = exception.InnerException?.Message ?? exception.Message;
        return text.Contains("Duplicate entry", StringComparison.OrdinalIgnoreCase)
            || text.Contains("UNIQUE constraint failed", StringComparison.OrdinalIgnoreCase)
            || text.Contains("duplicate key", StringComparison.OrdinalIgnoreCase);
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
