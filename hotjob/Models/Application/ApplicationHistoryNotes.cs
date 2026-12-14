namespace hotjob.Models.Application;

/// <summary>System-written notes on <see cref="ApplicationStatusHistory"/> rows.</summary>
public static class ApplicationHistoryNotes
{
    /// <summary>The employer closed the job, auto-rejecting open applications.</summary>
    public const string JobClosed = "Job closed";

    /// <summary>An administrator removed the job, auto-rejecting open applications.</summary>
    public const string JobRemovedByAdmin = "Job removed by admin";

    /// <summary>An administrator rejected the job, auto-rejecting open applications.</summary>
    public const string JobRejectedByAdmin = "Job rejected by admin";

    /// <summary>The job expired past its deadline, auto-rejecting open applications.</summary>
    public const string JobExpired = "Job expired";

    /// <summary>An administrator rejected the company, auto-rejecting open applications on its jobs.</summary>
    public const string CompanyRejectedByAdmin = "Company rejected by admin";

    /// <summary>An administrator deactivated the company, auto-rejecting open applications on its jobs.</summary>
    public const string CompanyDeactivatedByAdmin = "Company deactivated by admin";

    /// <summary>An administrator erased the candidate's personal data, withdrawing open applications.</summary>
    public const string CandidateDataErased = "Candidate data erased";

    /// <summary>The candidate became an employer, withdrawing their open applications.</summary>
    public const string CandidateBecameEmployer = "Candidate became an employer";

    /// <summary>True when the rejection came from closing the job, not from a hiring decision.</summary>
    public static bool IsAutoRejection(string? note) =>
        string.Equals(note, JobClosed, StringComparison.Ordinal)
        || string.Equals(note, JobRemovedByAdmin, StringComparison.Ordinal)
        || string.Equals(note, JobRejectedByAdmin, StringComparison.Ordinal)
        || string.Equals(note, JobExpired, StringComparison.Ordinal)
        || string.Equals(note, CompanyRejectedByAdmin, StringComparison.Ordinal)
        || string.Equals(note, CompanyDeactivatedByAdmin, StringComparison.Ordinal);
}
