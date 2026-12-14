using hotjob.DTOs.ML;
using hotjob.Services.ML;
using Microsoft.ML;
using Microsoft.ML.Data;

namespace hotjob.Tests.Support;

/// <summary>Deterministic model double for tests: a fixed uncalibrated prediction.</summary>
public sealed class FakeMatchModelStore(string? version = null, double probability = 0) : IMatchModelStore
{
    public string? ModelVersion { get; set; } = version;

    public double Probability { get; set; } = probability;

    public string ModelFilePath => "fake-model";

    public bool IsModelAvailable => ModelVersion is not null;

    /// <summary>How many times a prediction was requested through this double.</summary>
    public int PredictCallCount { get; private set; }

    public bool TryPredict(MatchFeatures features, out double probability)
    {
        PredictCallCount++;
        probability = Probability;
        return ModelVersion is not null;
    }

    public void Save(ITransformer model, DataViewSchema schema) => ModelVersion ??= "saved";

    public void Invalidate() => ModelVersion = null;

    /// <summary>How many times the serving model was retired through this double.</summary>
    public int RetireCallCount { get; private set; }

    public void RetireServingModel()
    {
        RetireCallCount++;
        ModelVersion = null;
    }
}
