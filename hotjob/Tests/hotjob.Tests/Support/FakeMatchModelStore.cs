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

    public bool TryPredict(MatchFeatures features, out double probability)
    {
        probability = Probability;
        return ModelVersion is not null;
    }

    public void Save(ITransformer model, DataViewSchema schema) => ModelVersion ??= "saved";

    public void Invalidate() => ModelVersion = null;
}
