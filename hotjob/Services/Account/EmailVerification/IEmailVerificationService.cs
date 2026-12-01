using hotjob.Services.Common;

namespace hotjob.Services.Account.EmailVerification;

public interface IEmailVerificationService
{
    Task<ServiceResult> ConfirmRegistrationAsync(string userId, string token, CancellationToken ct = default);
    Task<ServiceResult<string>> BeginEmailChangeAsync(string userId, string newEmail, CancellationToken ct = default);
    Task<ServiceResult> ConfirmEmailChangeAsync(string userId, string newEmail, string token, CancellationToken ct = default);
}
