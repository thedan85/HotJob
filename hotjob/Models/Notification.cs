using System.ComponentModel.DataAnnotations;

namespace hotjob.Models;

/// <summary>Values stored in <see cref="Notification.Kind"/>.</summary>
public static class NotificationKinds
{
    /// <summary>A newly published job matched a Premium candidate's best resume.</summary>
    public const string JobAlert = "JobAlert";

    public const string ApplicationSubmitted = "ApplicationSubmitted";
    public const string ApplicationWithdrawn = "ApplicationWithdrawn";
    /// <summary>A candidate's personal data was erased; their (kept) application has no personal data.</summary>
    public const string ApplicationErased = "ApplicationErased";
    public const string ApplicationStatusChanged = "ApplicationStatusChanged";
    public const string InterviewScheduled = "InterviewScheduled";
    public const string InterviewUpdated = "InterviewUpdated";
    public const string InterviewCancelled = "InterviewCancelled";
    public const string EmployerMessage = "EmployerMessage";
    public const string CompanyApproved = "CompanyApproved";
    public const string CompanyRejected = "CompanyRejected";
    public const string CompanySuspended = "CompanySuspended";
    public const string CompanyReactivated = "CompanyReactivated";
    public const string MembershipApproved = "MembershipApproved";
    public const string MembershipRejected = "MembershipRejected";
    public const string MembershipTransferred = "MembershipTransferred";
    public const string EmployerDeactivated = "EmployerDeactivated";
    public const string EmployerReactivated = "EmployerReactivated";
    public const string AdminBroadcast = "AdminBroadcast";
    /// <summary>An administrator approved or rejected the recipient's company.</summary>
    public const string CompanyReview = "CompanyReview";

    /// <summary>An administrator removed one of the recipient company's job postings.</summary>
    public const string JobModeration = "JobModeration";

    /// <summary>An administrator approved or rejected one of the recipient company's job postings.</summary>
    public const string JobReview = "JobReview";

    /// <summary>One of the recipient company's job postings expired past its deadline.</summary>
    public const string JobExpired = "JobExpired";

    /// <summary>An administrator announcement sent to a group of users.</summary>
    public const string Broadcast = "Broadcast";

    /// <summary>An administrator hid the recipient's own company review.</summary>
    public const string ReviewHidden = "ReviewHidden";
}

/// <summary>In-app notification for a user.</summary>
public class Notification
{
    public int Id { get; set; }

    [MaxLength(255)]
    public string UserId { get; set; } = default!;

    [Required, MaxLength(200)]
    public string Title { get; set; } = default!;

    [MaxLength(2000)]
    public string? Content { get; set; }

    /// <summary>Optional category used to filter notifications; null for free-form employer messages.</summary>
    [MaxLength(40)]
    public string? Kind { get; set; }

    /// <summary>Job this notification refers to, when it is about a specific posting.</summary>
    public int? RelatedJobPostingId { get; set; }

    /// <summary>
    /// Database-generated key: the related job for JobAlert rows, null otherwise.
    /// Backs the portable unique (UserId, JobAlertJobKey) index — MySQL has no
    /// partial indexes, so a filtered index would be silently dropped by Pomelo.
    /// Never set by application code.
    /// </summary>
    public int? JobAlertJobKey { get; set; }

    public bool IsRead { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>User receiving the notification.</summary>
    public Users.ApplicationUser User { get; set; } = default!;

    /// <summary>Related job posting; null when deleted or when the notification is not job-specific.</summary>
    public Job.JobPosting? RelatedJob { get; set; }

    /// <summary>Broadcast submission this copy belongs to; null for ordinary events.</summary>
    public int? BroadcastId { get; set; }

    /// <summary>Broadcast submission; no cascading delete.</summary>
    public NotificationBroadcast? Broadcast { get; set; }
}
