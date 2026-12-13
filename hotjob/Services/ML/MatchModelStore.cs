using hotjob.DTOs.ML;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.ML;
using Microsoft.ML.Data;

namespace hotjob.Services.ML;

/// <summary>One training row: the four features plus the hiring outcome label.</summary>
public sealed class MatchTrainingRow
{
    /// <summary>True when the application ended in an offer.</summary>
    public bool Label { get; set; }

    /// <summary>Share of the job's skill weight covered by the resume.</summary>
    public float MatchedWeightRatio { get; set; }

    /// <summary>Share of the job's required skills present on the resume.</summary>
    public float MatchedCountRatio { get; set; }

    /// <summary>Resume skill years minus the job's required experience.</summary>
    public float ExperienceGap { get; set; }

    /// <summary>1 when the resume has every required skill, else 0.</summary>
    public float HasAllRequired { get; set; }

    /// <summary>Candidate id the row came from. Grouping key for the train/test split only; never a feature.</summary>
    public int GroupId { get; set; }
}

/// <summary>Prediction produced by the FastTree binary classifier.</summary>
public sealed class MatchPrediction
{
    /// <summary>Model decision at the default 0.5 threshold.</summary>
    [ColumnName("PredictedLabel")]
    public bool PredictedLabel { get; set; }

    /// <summary>Probability of the positive (offered) class.</summary>
    public float Probability { get; set; }
}

/// <summary>Thread-safe access to the persisted match-scoring model.</summary>
public interface IMatchModelStore
{
    /// <summary>Absolute path of the configured model file.</summary>
    string ModelFilePath { get; }

    /// <summary>Whether the model file exists and loads successfully.</summary>
    bool IsModelAvailable { get; }

    /// <summary>Stable identifier of the active model file, or null when no model is loaded.</summary>
    string? ModelVersion { get; }

    /// <summary>Predicts the offer probability; false when no usable model is loaded.</summary>
    bool TryPredict(MatchFeatures features, out double probability);

    /// <summary>Atomically replaces the persisted model and makes it the active one in memory.</summary>
    void Save(ITransformer model, DataViewSchema schema);

    /// <summary>Drops the in-memory model so the next call reloads it from disk.</summary>
    void Invalidate();

    /// <summary>Quarantines the serving model file and drops the in-memory model (retired/untrusted run).</summary>
    void RetireServingModel();
}

/// <summary>
/// Lazily loads <c>App_Data/models/matchscore.zip</c>. A missing or corrupt file
/// disables model scoring (callers fall back to the weighted rule) without throwing.
/// </summary>
public sealed class MatchModelStore : IMatchModelStore
{
    private readonly MLContext mlContext = new(seed: 1);
    private readonly ILogger<MatchModelStore> logger;
    private readonly object sync = new();
    private ITransformer? model;
    private PredictionEngine<MatchTrainingRow, MatchPrediction>? predictionEngine;
    private string? modelVersion;
    private bool loadAttempted;

    /// <summary>Creates the store, resolving a relative model path against <paramref name="contentRootPath"/>.</summary>
    public MatchModelStore(
        IOptions<MatchScoreOptions> options,
        string contentRootPath,
        ILogger<MatchModelStore> logger)
    {
        this.logger = logger;
        var configured = options.Value.ModelPath;
        ModelFilePath = Path.GetFullPath(
            Path.IsPathRooted(configured) ? configured : Path.Combine(contentRootPath, configured));
    }

    public string ModelFilePath { get; }

    public bool IsModelAvailable
    {
        get
        {
            lock (sync)
            {
                EnsureLoaded();
                return model is not null;
            }
        }
    }

    public string? ModelVersion
    {
        get
        {
            lock (sync)
            {
                EnsureLoaded();
                return modelVersion;
            }
        }
    }

    public bool TryPredict(MatchFeatures features, out double probability)
    {
        lock (sync)
        {
            EnsureLoaded();
            probability = 0;
            if (model is null)
            {
                return false;
            }

            try
            {
                // ponytail: one engine per loaded model under the lock; creating one per call
                // serialised every score behind engine setup. Recreated only on load/save/invalidate.
                predictionEngine ??= mlContext.Model.CreatePredictionEngine<MatchTrainingRow, MatchPrediction>(model);
                var prediction = predictionEngine.Predict(new MatchTrainingRow
                {
                    MatchedWeightRatio = (float)features.MatchedWeightRatio,
                    MatchedCountRatio = (float)features.MatchedCountRatio,
                    ExperienceGap = (float)features.ExperienceGap,
                    HasAllRequired = features.HasAllRequired ? 1f : 0f
                });
                probability = prediction.Probability;
                return true;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // ponytail: a model that loaded but cannot predict is treated like a corrupt
                // file — log once and let every caller use the weighted rule.
                logger.LogWarning(exception, "Match model at {ModelPath} could not score; using weighted rule.", ModelFilePath);
                predictionEngine?.Dispose();
                predictionEngine = null;
                model = null;
                modelVersion = null;
                // Leave the latch unset so the next call reloads from disk instead of
                // staying disabled for the life of the process after one transient failure.
                loadAttempted = false;
                return false;
            }
        }
    }

    public void Save(ITransformer trainedModel, DataViewSchema schema)
    {
        lock (sync)
        {
            var directory = Path.GetDirectoryName(ModelFilePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var temporaryPath = $"{ModelFilePath}.{Guid.NewGuid():N}.tmp";
            PredictionEngine<MatchTrainingRow, MatchPrediction>? newEngine = null;
            try
            {
                using (var stream = File.Create(temporaryPath))
                {
                    mlContext.Model.Save(trainedModel, schema, stream);
                    // Flush to disk before the rename so a power loss cannot leave a
                    // truncated file visible under the final name.
                    stream.Flush(true);
                }

                // Build the engine before replacing the file: if this fails, the old
                // file and the old in-memory model stay consistent with each other.
                newEngine = mlContext.Model.CreatePredictionEngine<MatchTrainingRow, MatchPrediction>(trainedModel);
                File.Move(temporaryPath, ModelFilePath, overwrite: true);
                predictionEngine?.Dispose();
                predictionEngine = newEngine;
                newEngine = null;
                model = trainedModel;
                modelVersion = VersionFor(File.GetLastWriteTimeUtc(ModelFilePath));
                loadAttempted = true;
            }
            catch
            {
                newEngine?.Dispose();
                throw;
            }
            finally
            {
                if (File.Exists(temporaryPath))
                {
                    File.Delete(temporaryPath);
                }
            }
        }
    }

    public void Invalidate()
    {
        lock (sync)
        {
            predictionEngine?.Dispose();
            predictionEngine = null;
            model = null;
            modelVersion = null;
            loadAttempted = false;
        }
    }

    public void RetireServingModel()
    {
        lock (sync)
        {
            predictionEngine?.Dispose();
            predictionEngine = null;
            model = null;
            modelVersion = null;
            loadAttempted = false;

            if (!File.Exists(ModelFilePath))
            {
                return;
            }

            // Quarantine instead of delete so an operator can inspect or restore it.
            var quarantinePath = $"{ModelFilePath}.retired-{DateTime.UtcNow.Ticks:x}";
            try
            {
                File.Move(ModelFilePath, quarantinePath);
                logger.LogWarning("Retired match model at {ModelPath}; quarantined to {QuarantinePath}.", ModelFilePath, quarantinePath);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(exception, "Could not quarantine retired match model at {ModelPath}; deleting it.", ModelFilePath);
                try
                {
                    File.Delete(ModelFilePath);
                }
                catch (Exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    // ponytail: nothing else safe to do; the in-memory model is already dropped.
                }
            }
        }
    }

    private void EnsureLoaded()
    {
        if (loadAttempted)
        {
            return;
        }

        if (!File.Exists(ModelFilePath))
        {
            // Stay unlatched: a model file added later must be picked up on the next call.
            return;
        }

        try
        {
            model = mlContext.Model.Load(ModelFilePath, out _);
            modelVersion = VersionFor(File.GetLastWriteTimeUtc(ModelFilePath));
            predictionEngine?.Dispose();
            predictionEngine = null;
            predictionEngine = mlContext.Model.CreatePredictionEngine<MatchTrainingRow, MatchPrediction>(model);
            loadAttempted = true;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "Match model at {ModelPath} is unreadable; using weighted rule.", ModelFilePath);
            predictionEngine?.Dispose();
            predictionEngine = null;
            model = null;
            modelVersion = null;
        }
    }

    private static string VersionFor(DateTime timestamp) => timestamp.Ticks.ToString("x");
}
