using System.ComponentModel.DataAnnotations;
using hotjob.DTOs.Common;
using hotjob.Models.Application;

namespace hotjob.DTOs.Employer;

/// <summary>Query parameters for listing owned applications.</summary>
public sealed class ApplicantListQuery
{
    public int? JobPostingId { get; set; }
    public ApplicationStatus? Status { get; set; }
    public string? Search { get; set; }
    /// <summary>Null or "recent" = newest first; "match" = highest skill coverage first (computed on demand when no current row is stored; unscorable applicants sink last).</summary>
    public string? Sort { get; set; }
    /// <summary>Only applications whose skill coverage is at least this value (0–100); coverage is computed on demand when no current row is stored. Applicants whose job lists no required skills have no coverage and cannot meet a positive threshold.</summary>
    public double? MinMatch { get; set; }
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 20;
}

/// <summary>Server-paginated wrapper.</summary>
public class PagedResult<T>
{
    public IReadOnlyList<T> Items { get; set; } = Array.Empty<T>();
    public int Page { get; set; }
    public int PageSize { get; set; }
    public int TotalCount { get; set; }
    public int TotalPages { get; set; }
}

public sealed record ApplicantListItemResponse(
    int ApplicationId,
    int JobPostingId,
    string JobTitle,
    int CandidateId,
    string CandidateFullName,
    string? CandidateEmail,
    int ResumeId,
    string ResumeTitle,
    ApplicationStatus CurrentStatus,
    DateTime AppliedAt,
    double? MatchPercentage = null);

public sealed class ApplicantDetailResponse
{
    public int ApplicationId { get; set; }
    public int JobPostingId { get; set; }
    public string JobTitle { get; set; } = string.Empty;
    public int CandidateId { get; set; }
    public string CandidateFullName { get; set; } = string.Empty;
    public string? CandidateEmail { get; set; }
    public int ResumeId { get; set; }
    public string? CoverLetter { get; set; }
    public ApplicationStatus CurrentStatus { get; set; }
    public string? SnapshotFileUrl { get; set; }
    public string? SnapshotSummary { get; set; }
    public DateTime AppliedAt { get; set; }
    public bool IsSnapshot { get; set; }
    public bool SnapshotCorrupt { get; set; }
    public ResumeDetailDto Resume { get; set; } = new();
    public IReadOnlyList<HistoryDto> StatusHistory { get; set; } = Array.Empty<HistoryDto>();
    public IReadOnlyList<InterviewDto> Interviews { get; set; } = Array.Empty<InterviewDto>();
}

public sealed class ResumeDetailDto
{
    public int Id { get; set; }
    public string Title { get; set; } = string.Empty;
    public string? Summary { get; set; }
    public string? FileUrl { get; set; }
    public bool IsPrimary { get; set; }
    public IReadOnlyList<EducationDto> Educations { get; set; } = Array.Empty<EducationDto>();
    public IReadOnlyList<WorkExperienceDto> WorkExperiences { get; set; } = Array.Empty<WorkExperienceDto>();
    public IReadOnlyList<ResumeSkillDto> Skills { get; set; } = Array.Empty<ResumeSkillDto>();
}

public sealed record EducationDto(
    int Id,
    string SchoolName,
    string? Major,
    DateOnly? StartDate,
    DateOnly? EndDate,
    double? Gpa,
    string? Description);

public sealed record WorkExperienceDto(
    int Id,
    string CompanyName,
    string? JobTitle,
    DateOnly? StartDate,
    DateOnly? EndDate,
    string? Description);

public sealed record ResumeSkillDto(
    int SkillId,
    string SkillName,
    int YearsOfExperience);

public sealed record HistoryDto(
    int Id,
    ApplicationStatus Status,
    string? ChangedByUserId,
    string? Notes,
    DateTime ChangedAt,
    string? ChangedByName = null,
    string? InternalNotes = null);

public sealed record InterviewDto(
    int Id,
    int ApplicationId,
    int Round,
    DateTime InterviewDate,
    string? LocationOrLink,
    InterviewType? InterviewType,
    string? Notes,
    InterviewStatus Status,
    string? InternalNotes = null);

public sealed class UpdateStatusRequest
{
    /// <summary>Target status. Employer values: Viewed, Shortlisted, Interviewing, Offered, Rejected. Withdrawn is candidate-only.</summary>
    [Required]
    [EnumDataType(typeof(ApplicationStatus))]
    public ApplicationStatus Status { get; set; }

    [MaxLength(1000)]
    public string? Notes { get; set; }

    /// <summary>Employer-only; never sent to the candidate.</summary>
    [MaxLength(1000)]
    public string? InternalNotes { get; set; }
}

public sealed class CreateInterviewRequest
{
    /// <summary>1-based round number.</summary>
    [Range(1, 100)]
    public int Round { get; set; } = 1;

    /// <summary>Must be in the future (UTC). Example: 2026-10-05T09:00:00Z.</summary>
    [Required]
    public DateTime InterviewDate { get; set; }

    [MaxLength(2048)]
    public string? LocationOrLink { get; set; }

    [EnumDataType(typeof(InterviewType))]
    public InterviewType? InterviewType { get; set; }

    [MaxLength(2000)]
    public string? Notes { get; set; }

    /// <summary>Employer-only; never sent to the candidate.</summary>
    [MaxLength(2000)]
    public string? InternalNotes { get; set; }
}

public sealed class UpdateInterviewRequest
{
    [Range(1, 100)]
    public int? Round { get; set; }

    /// <summary>Must be in the future (UTC), as in CreateInterviewRequest. Example: 2026-10-05T09:00:00Z.</summary>
    public DateTime? InterviewDate { get; set; }

    [MaxLength(2048)]
    public string? LocationOrLink { get; set; }

    [EnumDataType(typeof(InterviewType))]
    public InterviewType? InterviewType { get; set; }

    [MaxLength(2000)]
    public string? Notes { get; set; }

    /// <summary>Employer-only; never sent to the candidate.</summary>
    [MaxLength(2000)]
    public string? InternalNotes { get; set; }

    [EnumDataType(typeof(InterviewStatus))]
    public InterviewStatus? Status { get; set; }
}

public sealed class SendNotificationRequest
{
    // Boundaries match NotifyAsync, which validates after trimming rather than truncating.
    [Required, TrimmedMaxLength(200)]
    public string Title { get; set; } = string.Empty;

    [TrimmedMaxLength(2000)]
    public string? Content { get; set; }
}

public sealed record InterviewResponse(
    int Id,
    int ApplicationId,
    int Round,
    DateTime InterviewDate,
    string? LocationOrLink,
    InterviewType? InterviewType,
    string? Notes,
    InterviewStatus Status,
    string? InternalNotes = null);

public sealed record NotificationResponse(
    int Id,
    string UserId,
    string Title,
    string? Content,
    bool IsRead,
    DateTime CreatedAt);
