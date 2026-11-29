using hotjob.DTOs.Notifications;
using hotjob.Services.Common;

namespace hotjob.Services.Admin;

/// <summary>Sends one admin broadcast synchronously and safely under same-key retries.</summary>
public interface IAdminBroadcastService
{
    Task<ServiceResult<BroadcastResultDto>> SendAsync(
        CreateBroadcastRequest request,
        CancellationToken cancellationToken = default);
}
