using hotjob.Services.Common;

namespace hotjob.Services.Account.EmailChange;

public sealed record EmailChangeChallengeStatus(string Id, string Email, DateTimeOffset ExpiresAt, DateTimeOffset ResendAfter);
public sealed record EmailChangeStatus(bool Eligible, EmailChangeChallengeStatus? Challenge);

public interface IEmailChangeService
{
    Task<ServiceResult<EmailChangeStatus>> GetStatusAsync(CancellationToken ct = default);
    Task<ServiceResult<string>> BeginAsync(string currentPassword, string newEmail, string confirmation, CancellationToken ct = default);
    Task<ServiceResult> ConfirmAsync(string challengeId, string code, CancellationToken ct = default);
    Task<ServiceResult> CancelAsync(CancellationToken ct = default);
}
