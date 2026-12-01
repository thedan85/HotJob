using hotjob.Services.Common;

namespace hotjob.Services.Account.EmailVerification;

public interface IEmailVerificationService
{
    Task<ServiceResult> ConfirmRegistrationAsync(string userId, string token, CancellationToken ct = default);
}
