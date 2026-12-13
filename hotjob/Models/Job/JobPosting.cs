using System.ComponentModel.DataAnnotations;

namespace hotjob.Models.Job;

/// <summary>Lifecycle state of a job posting.</summary>
/// <remarks>
/// Persisted as <c>int</c>. Values are pinned explicitly: Draft..Expired keep the numbers they had
/// before the admin-approval states were added, so existing rows keep their meaning.
/// Never reorder or renumber these.
/// </remarks>
public enum JobStatus
{
    Draft = 0,
    Published = 1,
    Closed = 2,
    Expired = 3,
    PendingApproval = 4,
    Approved = 5,
    Rejected = 6
}

/// <summary>Employment type of a job posting.</summary>
public enum JobType
{
    FullTime,
    PartTime,
    Contract,
    Internship,
    Freelance,
    Remote
}

/// <summary>Job posting published by a company.</summary>
public class JobPosting
{
    public int Id { get; set; }

    public int CompanyProfileId { get; set; }

    public int? CreatedByEmployerId { get; set; }

    [Required, MaxLength(200)]
    public string Title { get; set; } = default!;

    [Required, MaxLength(10000)]
    public string Description { get; set; } = default!;

    [Range(typeof(decimal), "0", "9999999999999999.99")]
    public decimal? SalaryMin { get; set; }

    [Range(typeof(decimal), "0", "9999999999999999.99")]
    public decimal? SalaryMax { get; set; }

    [Range(0, 50)]
    public int ExperienceRequired { get; set; }

    public JobType JobType { get; set; } = JobType.FullTime;

    public DateTime? ExpiryDate { get; set; }

    public JobStatus Status { get; set; } = JobStatus.Draft;

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>The posting is "featured" (listed first) while this is in the future.</summary>
    public DateTime? FeaturedUntil { get; set; }
    /// <summary>When this job was submitted for approval.</summary>
    public DateTime? SubmittedForApprovalAt { get; set; }

    /// <summary>When this job was approved/rejected by admin.</summary>
    public DateTime? ReviewedAt { get; set; }

    /// <summary>
    /// When job-alert fan-out completed for this posting; null while a publish-time
    /// fan-out is pending, failed, or was interrupted. The startup/periodic sweep
    /// re-runs fan-out for published jobs with a null marker (alerts are deduped).
    /// </summary>
    public DateTime? AlertsFanOutCompletedAt { get; set; }

    /// <summary>
    /// Consecutive failed fan-out runs; the sweep dead-letters the job after
    /// <c>MaxFanOutAttempts</c> so one stuck job cannot starve the batch.
    /// </summary>
    public int AlertsFanOutAttempts { get; set; }

    /// <summary>Admin who reviewed this job.</summary>
    [MaxLength(255)]
    public string? ReviewedByAdminId { get; set; }

    /// <summary>Rejection reason if status is Rejected.</summary>
    [MaxLength(1000)]
    public string? RejectionReason { get; set; }

    /// <summary>Company that owns this posting.</summary>
    /// <summary>When an administrator removed this posting for a policy violation; null otherwise. Removed postings stay Closed.</summary>
    public DateTime? ModeratedAt { get; set; }

    [MaxLength(255)]
    public string? ModeratedByAdminId { get; set; }

    /// <summary>Why the posting was removed; shown to the employer.</summary>
    [MaxLength(500)]
    public string? ModerationReason { get; set; }

    public Users.CompanyProfile Company { get; set; } = default!;

    /// <summary>Employer who created this posting. Null if the author left.</summary>
    public Users.Employer? CreatedBy { get; set; }

    /// <summary>Admin who reviewed this job posting.</summary>
    public Users.ApplicationUser? ReviewedBy { get; set; }

    /// <summary>Administrator who removed the posting; null when not removed or that account is gone.</summary>
    public Users.ApplicationUser? ModeratedBy { get; set; }

    /// <summary>Required skills with importance weights.</summary>
    public ICollection<JobSkill> JobSkills { get; set; } = new List<JobSkill>();

    /// <summary>Category mappings of this posting.</summary>
    public ICollection<JobCategoryMapping> CategoryMappings { get; set; } = new List<JobCategoryMapping>();

    /// <summary>Applications submitted to this posting.</summary>
    public ICollection<Application.Application> Applications { get; set; } = new List<Application.Application>();

    /// <summary>Candidates that bookmarked this posting.</summary>
    public ICollection<SavedJob> SavedBy { get; set; } = new List<SavedJob>();

    /// <summary>ML match scores computed for this posting.</summary>
    public ICollection<ML.MatchScore> MatchScores { get; set; } = new List<ML.MatchScore>();
}
