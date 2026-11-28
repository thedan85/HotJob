using System.ComponentModel.DataAnnotations;

namespace hotjob.DTOs.Admin;

/// <summary>Who an admin announcement goes to. Only active accounts ever receive one.</summary>
public enum BroadcastAudience
{
    /// <summary>Every active candidate and employer account.</summary>
    All,
    Candidates,
    Employers,
    /// <summary>Active members of one company (<see cref="AdminBroadcastRequest.CompanyId"/>).</summary>
    Company
}

public sealed class AdminBroadcastRequest
{
    public BroadcastAudience Audience { get; set; }

    /// <summary>Required when <see cref="Audience"/> is <see cref="BroadcastAudience.Company"/>.</summary>
    public int? CompanyId { get; set; }

    [Required, MaxLength(200)]
    public string Title { get; set; } = string.Empty;

    [Required, MaxLength(2000)]
    public string Content { get; set; } = string.Empty;
}

public sealed record AdminBroadcastResultDto(int Recipients);
