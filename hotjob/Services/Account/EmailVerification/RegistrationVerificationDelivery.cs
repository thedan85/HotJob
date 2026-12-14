using System.Text;
using hotjob.Models.Users;
using hotjob.Services.Account.PasswordRecovery;
using hotjob.Services.Email;
using hotjob.Services.Email.Templates;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;

namespace hotjob.Services.Account.EmailVerification;

/// <summary>Delivers registration confirmation without logging verification links.</summary>
public sealed class RegistrationVerificationDelivery(
    UserManager<ApplicationUser> users,
    IEmailSender sender,
    PublicBaseUrlProvider publicBaseUrl,
    IOptions<PasswordResetOptions> options,
    ILogger<RegistrationVerificationDelivery> logger,
    PasswordResetCallerContext? caller = null)
{
    public async Task<bool> SendAsync(string userId, CancellationToken ct = default, string? requestOrigin = null)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            var baseUrl = publicBaseUrl.Resolve(requestOrigin ?? caller?.Origin);
            if (baseUrl is null) return false;
            // The development sender writes complete message bodies to logs; the
            // unconfigured sender reports success without sending anything.
            if (sender is DevelopmentEmailSender or NotConfiguredEmailSender) return false;
            var user = await users.FindByIdAsync(userId);
            if (user is null || !user.IsActive || user.EmailConfirmed || string.IsNullOrWhiteSpace(user.Email))
                return false;
            // Rotate first so links mailed earlier stop validating.
            var stampResult = await users.UpdateSecurityStampAsync(user);
            if (!stampResult.Succeeded) return false;

            var raw = await users.GenerateEmailConfirmationTokenAsync(user);
            var token = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(raw));
            var link = EmailVerificationLink.Build(baseUrl, user.Id, token);
            var message = EmailVerificationTemplate.Render(
                new EmailVerificationEmailModel(link, options.Value.TokenLifetime));
            await sender.SendAsync(user.Email, message.Subject, message.Html, ct);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            logger.LogWarning("Verification delivery failed ({FailureType}).", exception.GetType().Name);
            return false;
        }
    }
}
