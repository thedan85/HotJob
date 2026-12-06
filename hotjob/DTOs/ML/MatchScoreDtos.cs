namespace hotjob.DTOs.ML;

/// <summary>
/// The four model inputs extracted from a resume/job pair (contract D9).
/// Ratios are 0–1; the experience gap is not clamped.
/// </summary>
public sealed record MatchFeatures(
    double MatchedWeightRatio,
    double MatchedCountRatio,
    double ExperienceGap,
    bool HasAllRequired);

/// <summary>
/// Basic match result shown to every signed-in candidate. When
/// <see cref="Available"/> is false the UI hides the badge and shows
/// <see cref="Message"/> instead.
/// </summary>
public sealed record MatchScoreDto(
    bool Available,
    int JobPostingId,
    int ResumeId,
    double MatchPercentage,
    string? AlgorithmUsed,
    DateTime? CalculatedAt,
    string? Message);

/// <summary>A required job skill with the candidate's years and the posting's per-skill minimum.</summary>
public sealed record MatchSkillDetailDto(
    int SkillId,
    string SkillName,
    double ImportanceWeight,
    int MinYears,
    int ResumeYears);

/// <summary>Premium-only breakdown of a match with concrete improvement hints.</summary>
public sealed record AdvancedMatchScoreDto(
    int JobPostingId,
    int ResumeId,
    double MatchPercentage,
    string AlgorithmUsed,
    IReadOnlyList<MatchSkillDetailDto> MatchedSkills,
    IReadOnlyList<MatchSkillDetailDto> MissingSkills,
    double ExperienceGap,
    bool HasAllRequired,
    IReadOnlyList<string> ImprovementHints,
    // Raw, uncalibrated output of the active model on a 0-100 scale. Not an estimated
    // offer probability or a guarantee; null when no model is usable.
    double? ModelPredictionScore = null,
    // Version of the active model that produced ModelPredictionScore.
    string? ModelVersion = null);

/// <summary>Seed counts plus the training run produced by the dev-only synthetic demo.</summary>
public sealed record SyntheticMatchTrainingResultDto(
    int CandidateCount,
    int CandidateCreated,
    int ApplicationCount,
    int ApplicationCreated,
    int OfferedCount,
    int RejectedCount,
    int WithdrawnCount,
    MatchTrainingResultDto Training);

/// <summary>Outcome of one model training run, shaped for a future admin screen.</summary>
public sealed record MatchTrainingResultDto(
    bool Trained,
    bool Promoted,
    int RecordCount,
    double? Accuracy,
    string? ModelPath,
    string Message);
