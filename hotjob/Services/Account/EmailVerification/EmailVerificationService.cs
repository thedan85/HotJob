using System.Text;
using hotjob.Data;
using hotjob.Models.Users;
using hotjob.Services.Common;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;

namespace hotjob.Services.Account.EmailVerification;

public sealed class EmailVerificationService(UserManager<ApplicationUser> users, ApplicationDbContext db) : IEmailVerificationService
{
    public async Task<ServiceResult> ConfirmRegistrationAsync(
        string userId, string token, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(token) || token.Length > 8192)
            return Invalid();

        var user = await users.FindByIdAsync(userId);
        if (user is null || !user.IsActive || user.EmailConfirmed)
            return Invalid();

        string decoded;
        try
        {
            decoded = Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(token));
        }
        catch (FormatException)
        {
            return Invalid();
        }

        var result = await users.ConfirmEmailAsync(user, decoded);
        return result.Succeeded ? ServiceResult.Ok() : Invalid();
    }

    private static ServiceResult Invalid() =>
        ServiceResult.Fail(ServiceErrorType.Validation, "This verification link is invalid or has expired.");
}
