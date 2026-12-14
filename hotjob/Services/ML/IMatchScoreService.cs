using hotjob.DTOs.ML;
using hotjob.Services.Common;

namespace hotjob.Services.ML;

/// <summary>Scores resumes against job postings and trains the FastTree model (contract D9).</summary>
public interface IMatchScoreService
{
    /// <summary>
    /// Returns weighted skill coverage for one of the caller's resumes (primary when
    /// <paramref name="resumeId"/> is null), recomputing and upserting it when stale or
    /// carrying a legacy algorithm marker. Unrelated to any trained model.
    /// </summary>
    Task<ServiceResult<MatchScoreDto>> GetAsync(
        string? userId,
        int jobId,
        int? resumeId = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Computes (or reuses) weighted skill coverage for an explicit
    /// candidate/resume/job triple, persisting the current coverage row when
    /// missing or legacy-marked. This is the employer-side counterpart of
    /// <see cref="GetAsync"/>: the caller is not the candidate, so the candidate
    /// is identified directly instead of resolved from a user id. When the job
    /// lists no required skills the result has <c>Available == false</c> and no
    /// row is persisted — its <c>MatchPercentage</c> is then a placeholder, not
    /// a real 0%, and callers must not treat it as one.
    /// </summary>
    Task<ServiceResult<MatchScoreDto>> EnsureCoverageAsync(
        int candidateId,
        int jobId,
        int resumeId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns skill-coverage percentages for the caller's primary resume. Only rows
    /// with the current coverage marker are read; missing or legacy-marked rows are
    /// recomputed so list badges match the job detail page before the user opens it.
    /// </summary>
    Task<ServiceResult<IReadOnlyDictionary<int, double>>> GetStoredForJobsAsync(
        string? userId,
        IReadOnlyList<int> jobIds,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Premium-only breakdown. Free candidates get an unauthorized result with no
    /// breakdown data (including the optional raw model signal), regardless of what
    /// the client asks for.
    /// </summary>
    Task<ServiceResult<AdvancedMatchScoreDto>> GetAdvancedAsync(
        string? userId,
        int jobId,
        int resumeId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Trains from finished real applications (apply-time snapshots only; synthetic,
    /// deactivated and erased users excluded) and promotes the model only when its
    /// candidate-grouped hold-out accuracy beats the active model's on a usable
    /// hold-out. Requires an administrator id and writes an admin audit entry.
    /// Safe to call with too little data: it reports "insufficient data" and keeps
    /// the weighted rule.
    /// </summary>
    Task<ServiceResult<MatchTrainingResultDto>> TrainAsync(
        string? trainedByUserId,
        CancellationToken cancellationToken = default);
}
