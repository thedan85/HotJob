using hotjob.Models;
using hotjob.Models.Application;
using hotjob.Models.Users;
using Microsoft.EntityFrameworkCore.Storage;

namespace hotjob.Repositories.Employer;

/// <summary>
/// Pre-sync tracked values of a Modified application whose status property
/// was synced to the database by a CAS. Passed back to
/// <see cref="IApplicantRepository.RestoreApplicationStatusSyncAsync"/> if
/// the caller's transaction rolls back, so the tracked entry returns to its
/// exact pre-CAS state (other pending edits preserved).
/// </summary>
public sealed record ApplicationStatusSync(
    Application TrackedApplication,
    ApplicationStatus OriginalValue,
    ApplicationStatus CurrentValue);

/// <summary>Result of <see cref="IApplicantRepository.TryUpdateApplicationStatusAsync"/>.</summary>
public sealed record ApplicationStatusCasResult(int Affected, ApplicationStatusSync? Sync);

/// <summary>One owned application reduced to the ids needed to (re)compute its skill-coverage score.</summary>
public sealed record ApplicantMatchCandidate(int CandidateId, int JobPostingId, int ResumeId);

/// <summary>
/// Pre-sync tracked values of an interview whose Status/Revision were synced
/// by <see cref="IApplicantRepository.CancelScheduledInterviewsAsync"/>.
/// Passed back to
/// <see cref="IApplicantRepository.RestoreInterviewCancellationSyncsAsync"/>
/// if the caller's transaction rolls back.
/// </summary>
public sealed record InterviewCancellationSync(
    Interview TrackedInterview,
    InterviewStatus OriginalStatus,
    InterviewStatus CurrentStatus,
    long OriginalRevision,
    long CurrentRevision);

public interface IApplicantRepository
{
    Task<global::hotjob.Models.Users.Employer?> GetEmployerByUserIdAsync(string userId, CancellationToken cancellationToken = default);

    Task<(IReadOnlyList<Application> Items, int TotalCount)> ListOwnedAsync(
        int companyProfileId,
        int? jobPostingId,
        ApplicationStatus? status,
        string? search,
        int page,
        int pageSize,
        string? sort = null,
        double? minMatch = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyDictionary<(int JobPostingId, int ResumeId), double>> ListMatchScoresAsync(
        IReadOnlyCollection<(int JobPostingId, int ResumeId)> keys,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Every owned application matching the non-match filters (company, job,
    /// status, search), unpaged, reduced to scoring ids. The caller scores the
    /// ones without a current coverage row before a match-filtered or
    /// match-sorted <see cref="ListOwnedAsync"/>, so filtering/paging see real
    /// coverage for all of them rather than only for previously scored rows.
    /// </summary>
    Task<IReadOnlyList<ApplicantMatchCandidate>> ListMatchScoringCandidatesAsync(
        int companyProfileId,
        int? jobPostingId,
        ApplicationStatus? status,
        string? search,
        CancellationToken cancellationToken = default);

    Task<Application?> GetOwnedDetailAsync(
        int companyProfileId,
        int applicationId,
        CancellationToken cancellationToken = default);

    Task<Application?> GetOwnedForUpdateAsync(
        int companyProfileId,
        int applicationId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Locks the owned application row until the caller's transaction commits
    /// or rolls back, and verifies its status is still
    /// <paramref name="expectedStatus"/>. Must be the first write/locking read
    /// of that transaction. Provider-appropriate: MySQL uses a
    /// <c>SELECT … FOR UPDATE</c> current read (same-value updates cannot be
    /// trusted there — MySQL reports rows changed, not matched); SQLite uses
    /// a conditional same-value update as the transaction's first write,
    /// which takes the write lock and whose matched-row count is reliable.
    /// Returns false when the application is missing, not owned, or its
    /// status changed after the caller's read.
    /// </summary>
    Task<bool> TryLockOwnedApplicationAsync(
        int companyProfileId,
        int applicationId,
        ApplicationStatus expectedStatus,
        CancellationToken cancellationToken = default,
        DateTime? expectedAppliedAt = null);

    Task<bool> IsApplicationOwnedAsync(
        int companyProfileId,
        int applicationId,
        CancellationToken cancellationToken = default);

    /// <summary>Checks an application user's active flag without loading private profile data.</summary>
    Task<bool> IsUserActiveAsync(string userId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Locked recheck for use inside the caller's transaction: takes the user
    /// row lock (SELECT … FOR UPDATE on MySQL; same-value conditional write
    /// elsewhere, held to transaction end) and returns the current active
    /// flag as a current read, so a deactivation cannot commit between this
    /// check and the caller's commit. Must be called inside a transaction.
    /// </summary>
    Task<bool> IsUserActiveLockedAsync(string userId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creation-order cycle marker for one application: the Id of its latest
    /// "Application resubmitted" history row (written when a revived
    /// Withdrawn/Rejected row starts a fresh cycle), or 0 when the
    /// application was never revived. Interviews with a greater Id were
    /// created inside the current cycle; earlier ones belong to prior cycles
    /// regardless of their scheduled dates.
    /// </summary>
    Task<int> GetCycleStartInterviewIdAsync(int applicationId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Conditional status update scoped to the employer's application and its
    /// expected status. Returns the affected row count; an Unchanged tracked
    /// entry is detached so a later SaveChanges cannot overwrite the CAS,
    /// while a Modified tracked entry stays tracked with only its status
    /// property synced to the database value (its pre-sync values are returned
    /// in the result for rollback restoration via
    /// <see cref="RestoreApplicationStatusSyncAsync"/>).
    /// </summary>
    Task<ApplicationStatusCasResult> TryUpdateApplicationStatusAsync(
        int companyProfileId,
        int applicationId,
        ApplicationStatus expectedStatus,
        ApplicationStatus targetStatus,
        CancellationToken cancellationToken = default,
        DateTime? expectedAppliedAt = null);

    /// <summary>
    /// Restores a Modified tracked application's status property (current +
    /// original) to the values captured before a successful CAS sync, after
    /// the caller's transaction rolled back. Other pending edits on the entry
    /// are untouched. No-op if the entry is no longer tracked.
    /// </summary>
    Task RestoreApplicationStatusSyncAsync(
        ApplicationStatusSync sync,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<Interview>> ListInterviewsAsync(
        int applicationId,
        CancellationToken cancellationToken = default);

    Task<Interview?> GetOwnedInterviewForUpdateAsync(
        int companyProfileId,
        int interviewId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Conditional update of an owned interview's editable fields, guarded by
    /// revision. Never trusts the replacement's keys, ownership or revision.
    /// Detaches the tracked interview on both success and a lost CAS so a later
    /// SaveChanges cannot replay stale values. When
    /// <paramref name="requireOpenApplication"/> is set (reschedule/complete),
    /// the database also requires the application to not be Offered, Rejected
    /// or Withdrawn at write time; plain cancellation leaves it unset.
    /// </summary>
    Task<int> TryUpdateInterviewAsync(
        int companyProfileId,
        int interviewId,
        long expectedRevision,
        Interview replacement,
        bool requireOpenApplication = false,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Cancels every still-Scheduled interview of one application and advances
    /// each revision by one, inside the caller's transaction. Completed and
    /// already-Cancelled rows are untouched, so an employer edit begun at the
    /// pre-cancellation revision loses its guarded update. Tracked affected
    /// rows have their Status/Revision synced to the written values (other
    /// pending edits preserved) and those pre-sync values are returned for
    /// rollback restoration via
    /// <see cref="RestoreInterviewCancellationSyncsAsync"/>.
    /// </summary>
    Task<IReadOnlyList<InterviewCancellationSync>> CancelScheduledInterviewsAsync(
        int applicationId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Restores tracked interviews' Status/Revision (current + original) to
    /// the values captured before a bulk cancellation sync, after the
    /// caller's transaction rolled back. Other pending edits on those rows
    /// are untouched. Entries no longer tracked are skipped.
    /// </summary>
    Task RestoreInterviewCancellationSyncsAsync(
        IReadOnlyList<InterviewCancellationSync> syncs,
        CancellationToken cancellationToken = default);

    void AddHistory(ApplicationStatusHistory history);

    void AddNotification(Notification notification);

    /// <summary>Detaches only the exact entity instance added by the caller.</summary>
    void DetachHistory(ApplicationStatusHistory history);

    /// <summary>Detaches only the exact entity instance added by the caller.</summary>
    void DetachNotification(Notification notification);

    void AddInterview(Interview interview);

    /// <summary>Detaches only the exact entity instance added by the caller.</summary>
    void DetachInterview(Interview interview);

    Task<int> SaveChangesAsync(CancellationToken cancellationToken = default);

    Task<IDbContextTransaction> BeginTransactionAsync(CancellationToken cancellationToken = default);
}
