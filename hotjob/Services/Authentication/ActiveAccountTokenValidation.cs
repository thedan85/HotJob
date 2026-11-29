using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using hotjob.Data;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;

namespace hotjob.Services.Authentication;

/// <summary>
/// JWT bearer hook: a signature-valid access token is still rejected when its user no longer
/// exists, has been disabled, or has had its sessions ended (security stamp rotated by a
/// password reset or change, email change, lock or data erasure), so those take effect on the
/// next API call instead of when the token expires.
/// </summary>
public static class ActiveAccountTokenValidation
{
    public static async Task RejectInactiveAccountAsync(TokenValidatedContext context)
    {
        var principal = context.Principal;
        var userId = principal?.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? principal?.FindFirstValue(JwtRegisteredClaimNames.Sub);
        if (string.IsNullOrWhiteSpace(userId))
        {
            context.Fail("The access token does not identify a user.");
            return;
        }

        var db = context.HttpContext.RequestServices.GetRequiredService<ApplicationDbContext>();
        var account = await db.Users
            .AsNoTracking()
            .Where(user => user.Id == userId)
            .Select(user => new { user.IsActive, user.SecurityStamp })
            .FirstOrDefaultAsync(context.HttpContext.RequestAborted)
            .ConfigureAwait(false);
        if (account is not { IsActive: true })
        {
            context.Fail("Account is disabled.");
            return;
        }

        if (!SessionStamp.Matches(principal!.FindFirstValue(SessionStamp.ClaimType), account.SecurityStamp))
        {
            context.Fail("This session has ended. Sign in again.");
        }
    }
}
