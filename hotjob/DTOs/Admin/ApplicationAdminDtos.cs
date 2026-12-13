using hotjob.Models.Application;

namespace hotjob.DTOs.Admin;

/// <summary>Filters for the admin application list. Every field is optional.</summary>
public sealed class AdminApplicationQuery
{
    /// <summary>Matches candidate email or name, job title or company name.</summary>
    public string? Search { get; init; }

    public ApplicationStatus? Status { get; init; }

    public int? CompanyId { get; init; }

    public int? JobId { get; init; }

    public int Page { get; init; } = 1;

    public int PageSize { get; init; } = 20;
}

public sealed record AdminApplicationListItemDto(
    int Id,
    DateTime AppliedAt,
    string Status,
    int JobId,
    string JobTitle,
    int CompanyId,
    string CompanyName,
    string CandidateUserId,
    string CandidateName,
    string CandidateEmail);

/// <summary>Everything about one application an admin needs to settle a dispute. Read only.</summary>
public sealed record AdminApplicationDetailDto(
    int Id,
    DateTime AppliedAt,
    string Status,
    string? CoverLetter,
    int JobId,
    string JobTitle,
    string JobStatus,
    string? JobModerationReason,
    int CompanyId,
    string CompanyName,
    string CandidateUserId,
    string CandidateName,
    string CandidateEmail,
    bool CandidateAnonymized,
    ResumeSnapshot? Snapshot,
    string? SnapshotSummary,
    string? SnapshotFileUrl,
    IReadOnlyList<AdminApplicationHistoryDto> History,
    IReadOnlyList<AdminApplicationInterviewDto> Interviews,
    IReadOnlyList<AdminApplicationMessageDto> Messages);

public sealed record AdminApplicationHistoryDto(
    DateTime ChangedAt,
    string Status,
    string? ChangedByEmail,
    string? Notes);

public sealed record AdminApplicationInterviewDto(
    DateTime InterviewDate,
    string? Type,
    string? LocationOrLink,
    string Status,
    string? Notes);

/// <summary>A notification the candidate received about this job (status changes, employer messages).</summary>
public sealed record AdminApplicationMessageDto(
    DateTime CreatedAt,
    string Title,
    string? Content,
    bool IsRead);

public sealed record AdminAnonymizeRequest(string Reason, string ConfirmEmail);

/// <summary>What was removed when a candidate's personal data was erased.</summary>
public sealed record AdminAnonymizeResultDto(
    int ResumesDeleted,
    int ResumesScrubbed,
    int ApplicationsScrubbed,
    int FilesDeleted,
    int ApplicationsWithdrawn = 0,
    int InterviewsCancelled = 0,
    int FilesFailed = 0);
