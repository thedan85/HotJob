using hotjob.DTOs.Notifications;
using hotjob.Services.Common;

namespace hotjob.Services.Admin;

/// <summary>Sends one admin broadcast synchronously and safely under same-key retries.</summary>
public interface IAdminBroadcastService
{
    Task<ServiceResult<BroadcastResultDto>> SendAsync(
        CreateBroadcastRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>Counts active recipients for an audience without sending anything.</summary>
    Task<ServiceResult<int>> CountRecipientsAsync(
        string? audience,
        int? companyId,
        CancellationToken cancellationToken = default);
}
