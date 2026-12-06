using System.ComponentModel.DataAnnotations;
using hotjob.DTOs.Common;

namespace hotjob.DTOs.Notifications;

/// <summary>One admin broadcast intent. RequestId must stay stable across retries of that intent.</summary>
public sealed class CreateBroadcastRequest
{
    public Guid RequestId { get; set; }

    [Required]
    public string Audience { get; set; } = "All";

    /// <summary>Required when <see cref="Audience"/> is "Company".</summary>
    public int? CompanyId { get; set; }

    [Required, TrimmedMaxLength(200)]
    public string Title { get; set; } = string.Empty;

    [Required, TrimmedMaxLength(2000)]
    public string Content { get; set; } = string.Empty;
}

/// <summary>Committed result, returned unchanged for a same-key replay.</summary>
public sealed record BroadcastResultDto(int BroadcastId, int RecipientCount, DateTime CreatedAt);
