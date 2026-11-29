using hotjob.Models;
using hotjob.Models.Application;
using hotjob.Models.Users;
using Microsoft.EntityFrameworkCore.Storage;

namespace hotjob.Repositories.Employer;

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

    Task<Application?> GetOwnedDetailAsync(
        int companyProfileId,
        int applicationId,
        CancellationToken cancellationToken = default);

    Task<Application?> GetOwnedForUpdateAsync(
        int companyProfileId,
        int applicationId,
        CancellationToken cancellationToken = default);

    Task<bool> IsApplicationOwnedAsync(
        int companyProfileId,
        int applicationId,
        CancellationToken cancellationToken = default);

    /// <summary>Checks an application user's active flag without loading private profile data.</summary>
    Task<bool> IsUserActiveAsync(string userId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Conditional status update scoped to the employer's application and its
    /// expected status. Returns the affected row count and detaches that row's
    /// tracked entry on success so a later SaveChanges cannot overwrite the CAS.
    /// </summary>
    Task<int> TryUpdateApplicationStatusAsync(
        int companyProfileId,
        int applicationId,
        ApplicationStatus expectedStatus,
        ApplicationStatus targetStatus,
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
    /// SaveChanges cannot replay stale values.
    /// </summary>
    Task<int> TryUpdateInterviewAsync(
        int companyProfileId,
        int interviewId,
        long expectedRevision,
        Interview replacement,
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
