using System.ComponentModel.DataAnnotations;

namespace hotjob.Models;

/// <summary>One admin broadcast send intent and its persisted recipient count.</summary>
public class NotificationBroadcast
{
    public int Id { get; set; }

    /// <summary>Server-resolved actor id, kept as audit metadata without a user FK.</summary>
    [Required, MaxLength(255)]
    public string AdminUserId { get; set; } = default!;

    /// <summary>Client-supplied idempotency key for one send intent.</summary>
    public Guid RequestId { get; set; }

    [Required, MaxLength(20)]
    public string Audience { get; set; } = default!;

    [Required, MaxLength(200)]
    public string Title { get; set; } = default!;

    [Required, MaxLength(2000)]
    public string Content { get; set; } = default!;

    public int RecipientCount { get; set; }

    public DateTime CreatedAt { get; set; }
}
