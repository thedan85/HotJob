using System.ComponentModel.DataAnnotations;
using System.Data;
using System.Security.Claims;
using hotjob.Data;
using hotjob.Models.Users;
using hotjob.Services.Authentication;
using hotjob.Services.Common;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace hotjob.Services.Account.EmailChange;

public sealed class EmailChangeService(
    AuthenticationStateProvider authentication,
    UserManager<ApplicationUser> users,
    ApplicationDbContext db,
    CircuitDbGate gate,
    EmailChangeChallengeStore challenges,
    EmailChangeEmail delivery,
    IAuthService authService,
    ILogger<EmailChangeService> logger) : IEmailChangeService
{
    public Task<ServiceResult<EmailChangeStatus>> GetStatusAsync(CancellationToken ct = default) =>
        gate.RunAsync(async () =>
        {
            var id = await CurrentUserIdAsync();
            if (id is null) return ServiceResult<EmailChangeStatus>.Fail(ServiceErrorType.Unauthorized, "Not authenticated.");
            var user = await FindFreshAsync(id, ct);
            var eligible = await EligibleAsync(user, ct);
            return ServiceResult<EmailChangeStatus>.Ok(new(eligible, eligible ? challenges.GetStatus(id) : null));
        });

    public Task<ServiceResult<string>> BeginAsync(string currentPassword, string newEmail, string confirmation, CancellationToken ct = default) =>
        gate.RunAsync(() => BeginCoreAsync(currentPassword, newEmail, confirmation, ct));

    private async Task<ServiceResult<string>> BeginCoreAsync(string password, string email, string confirmation, CancellationToken ct)
    {
        var id = await CurrentUserIdAsync();
        if (id is null) return ServiceResult<string>.Fail(ServiceErrorType.Unauthorized, "Not authenticated.");
        ct.ThrowIfCancellationRequested();
        var address = email?.Trim();
        var confirm = confirmation?.Trim();
        if (string.IsNullOrWhiteSpace(password) || address is not { Length: > 0 and <= 254 } ||
            confirm is not { Length: > 0 and <= 254 } || !new EmailAddressAttribute().IsValid(address) ||
            !string.Equals(users.NormalizeEmail(address), users.NormalizeEmail(confirm), StringComparison.Ordinal))
            return ServiceResult<string>.Fail(ServiceErrorType.Validation, "Enter matching valid email addresses and your current password.");
        var user = await FindFreshAsync(id, ct);
        if (!await EligibleAsync(user, ct))
            return ServiceResult<string>.Fail(ServiceErrorType.Unauthorized, "This account cannot change email.");
        if (!challenges.ChargePassword(id) || await users.IsLockedOutAsync(user!) ||
            !await users.CheckPasswordAsync(user!, password))
            return ServiceResult<string>.Fail(ServiceErrorType.Unauthorized, "Unable to verify the current password.");
        var normalized = users.NormalizeEmail(address);
        if (normalized == users.NormalizeEmail(user!.Email))
            return ServiceResult<string>.Fail(ServiceErrorType.Validation, "The new email must be different.");
        if (await DestinationTakenAsync(address, id))
            return ServiceResult<string>.Fail(ServiceErrorType.Conflict, "The email address is unavailable.");
        if (!challenges.ChargeDelivery(id))
            return ServiceResult<string>.Fail(ServiceErrorType.Validation, "Please try again later.");
        var issued = challenges.Issue(id, user.Email!, address, normalized, user.SecurityStamp!);
        if (issued is null) return ServiceResult<string>.Fail(ServiceErrorType.Validation, "Please try again later.");
        try
        {
            await delivery.SendCodeAsync(address, issued.Code, issued.ExpiresAt, ct);
            if (!challenges.Activate(id, issued.Id))
                return ServiceResult<string>.Fail(ServiceErrorType.Validation, "Unable to send a verification code.");
            return ServiceResult<string>.Ok(issued.Id);
        }
        catch (Exception exception)
        {
            challenges.Consume(id, issued.Id);
            logger.LogWarning("Email change delivery failed ({FailureType}).", exception.GetType().Name);
            if (exception is OperationCanceledException && ct.IsCancellationRequested) throw;
            return ServiceResult<string>.Fail(ServiceErrorType.Validation, "Unable to send a verification code.");
        }
    }

    public Task<ServiceResult> ConfirmAsync(string challengeId, string code, CancellationToken ct = default) =>
        gate.RunAsync(() => ConfirmCoreAsync(challengeId, code, ct));

    private async Task<ServiceResult> ConfirmCoreAsync(string challengeId, string code, CancellationToken ct)
    {
        var id = await CurrentUserIdAsync();
        if (id is null) return ServiceResult.Fail(ServiceErrorType.Unauthorized, "Not authenticated.");
        if (challengeId is not { Length: 32 } || !challenges.ChargeVerification(id))
            return InvalidChallenge();
        var suppliedCode = code is { Length: 6 } && code.All(c => c is >= '0' and <= '9') ? code : "";
        var claim = challenges.Claim(id, challengeId, suppliedCode);
        if (claim is null) return InvalidChallenge();
        var committed = false;
        try
        {
            committed = await SessionIssuanceGate.RunAsync(() => CommitChangeAsync(id, claim, ct), ct);
        }
        catch (Exception exception)
        {
            logger.LogWarning("Email change failed ({FailureType}).", exception.GetType().Name);
            if (exception is OperationCanceledException && ct.IsCancellationRequested) throw;
        }
        finally
        {
            challenges.Consume(id, challengeId);
            if (!committed) db.ChangeTracker.Clear();
        }
        if (!committed) return InvalidChallenge();
        try { await delivery.SendNotificationAsync(claim.CurrentEmail, claim.Email, CancellationToken.None); }
        catch (Exception exception)
        {
            logger.LogWarning("Email change notification failed ({FailureType}).", exception.GetType().Name);
        }
        return ServiceResult.Ok();
    }

    private async Task<bool> CommitChangeAsync(string id, EmailChangeChallengeStore.ClaimData claim, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var user = await FindFreshAsync(id, ct);
        if (!await EligibleAsync(user, ct) || user!.SecurityStamp != claim.SecurityStamp ||
            !string.Equals(user.Email, claim.CurrentEmail, StringComparison.Ordinal) ||
            users.NormalizeEmail(claim.Email) != claim.NormalizedEmail ||
            !challenges.ClaimIsValid(id, claim.Id) || await DestinationTakenAsync(claim.Email, id))
            return false;
        var token = await users.GenerateChangeEmailTokenAsync(user, claim.Email);
        if (!(await users.ChangeEmailAsync(user, claim.Email, token)).Succeeded ||
            !(await users.SetUserNameAsync(user, claim.Email)).Succeeded ||
            !(await users.UpdateSecurityStampAsync(user)).Succeeded)
            return false;
        var revoked = await authService.LogoutAsync(null, id, ct);
        if (!revoked.Success || !challenges.ClaimIsValid(id, claim.Id)) return false;
        await transaction.CommitAsync(ct);
        return true;
    }

    private static ServiceResult InvalidChallenge() =>
        ServiceResult.Fail(ServiceErrorType.Validation, "The email change could not be confirmed.");

    public Task<ServiceResult> CancelAsync(CancellationToken ct = default) => gate.RunAsync(async () =>
    {
        ct.ThrowIfCancellationRequested();
        var id = await CurrentUserIdAsync();
        if (id is null) return ServiceResult.Fail(ServiceErrorType.Unauthorized, "Not authenticated.");
        return challenges.Cancel(id) ? ServiceResult.Ok() :
            ServiceResult.Fail(ServiceErrorType.Conflict, "The email change is already being confirmed.");
    });

    private async Task<string?> CurrentUserIdAsync()
    {
        var principal = (await authentication.GetAuthenticationStateAsync()).User;
        return principal.Identity?.IsAuthenticated == true ? principal.FindFirstValue(ClaimTypes.NameIdentifier) : null;
    }

    private async Task<ApplicationUser?> FindFreshAsync(string id, CancellationToken ct)
    {
        var user = await users.FindByIdAsync(id);
        if (user is not null) await db.Entry(user).ReloadAsync(ct);
        return user;
    }

    private async Task<bool> EligibleAsync(ApplicationUser? user, CancellationToken ct) =>
        user is { IsActive: true, EmailConfirmed: true, Email: not null, SecurityStamp: not null } &&
        await db.Candidates.AsNoTracking().AnyAsync(candidate => candidate.UserId == user.Id, ct) &&
        await users.IsInRoleAsync(user, AppRoles.Candidate) &&
        await users.HasPasswordAsync(user) && (await users.GetLoginsAsync(user)).Count == 0;

    private async Task<bool> DestinationTakenAsync(string email, string id)
    {
        var byEmail = await users.FindByEmailAsync(email);
        var byName = await users.FindByNameAsync(email);
        return (byEmail is not null && byEmail.Id != id) || (byName is not null && byName.Id != id);
    }
}
