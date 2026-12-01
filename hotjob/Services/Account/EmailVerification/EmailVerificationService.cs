using System.Text;
using System.Text.Json;
using System.ComponentModel.DataAnnotations;
using hotjob.Data;
using hotjob.Models.Users;
using hotjob.Services.Common;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;

namespace hotjob.Services.Account.EmailVerification;

public sealed class EmailVerificationService(UserManager<ApplicationUser> users, ApplicationDbContext db) : IEmailVerificationService
{
    private const string Provider = "HotJob.EmailChange";
    private const string Pending = "Pending";
    private sealed record PendingChange(string Email, string Id);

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

    public async Task<ServiceResult<string>> BeginEmailChangeAsync(string userId, string newEmail, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(newEmail) ||
            newEmail.Length > 256 || !new EmailAddressAttribute().IsValid(newEmail.Trim()))
            return ServiceResult<string>.Fail(ServiceErrorType.Validation, "Invalid email address.");
        newEmail = newEmail.Trim();
        var user = await users.FindByIdAsync(userId);
        if (user is null || !user.IsActive || !user.EmailConfirmed)
            return ServiceResult<string>.Fail(ServiceErrorType.Validation, "Unable to request an email change.");
        var existing = await users.FindByEmailAsync(newEmail);
        if (existing is not null)
            return ServiceResult<string>.Fail(ServiceErrorType.Conflict, "An account with this email already exists.");

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var pending = new PendingChange(newEmail, Guid.NewGuid().ToString("N"));
        var saved = await users.SetAuthenticationTokenAsync(user, Provider, Pending, JsonSerializer.Serialize(pending));
        if (!saved.Succeeded)
            return ServiceResult<string>.Fail(ServiceErrorType.Conflict, "Unable to request an email change.");
        var raw = await users.GenerateChangeEmailTokenAsync(user, newEmail);
        var token = pending.Id + "." + WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(raw));
        await transaction.CommitAsync(ct);
        return ServiceResult<string>.Ok(token);
    }

    public async Task<ServiceResult> ConfirmEmailChangeAsync(string userId, string newEmail, string token, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(newEmail) ||
            string.IsNullOrWhiteSpace(token) || token.Length > 8192) return Invalid();
        var parts = token.Split('.', 2);
        if (parts.Length != 2) return Invalid();
        string decoded;
        try { decoded = Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(parts[1])); }
        catch (FormatException) { return Invalid(); }

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var user = await users.FindByIdAsync(userId);
        if (user is null || !user.IsActive || !user.EmailConfirmed) return Invalid();
        var stored = await users.GetAuthenticationTokenAsync(user, Provider, Pending);
        PendingChange? pending;
        try { pending = stored is null ? null : JsonSerializer.Deserialize<PendingChange>(stored); }
        catch (JsonException) { return Invalid(); }
        if (pending is null || pending.Id != parts[0] ||
            !string.Equals(pending.Email, newEmail.Trim(), StringComparison.OrdinalIgnoreCase))
            return Invalid();
        var existing = await users.FindByEmailAsync(pending.Email);
        if (existing is not null) return Invalid();
        var changed = await users.ChangeEmailAsync(user, pending.Email, decoded);
        if (!changed.Succeeded) return Invalid();
        var username = await users.SetUserNameAsync(user, pending.Email);
        if (!username.Succeeded) return Invalid();
        var removed = await users.RemoveAuthenticationTokenAsync(user, Provider, Pending);
        if (!removed.Succeeded) return Invalid();
        await transaction.CommitAsync(ct);
        return ServiceResult.Ok();
    }

    private static ServiceResult Invalid() =>
        ServiceResult.Fail(ServiceErrorType.Validation, "This verification link is invalid or has expired.");
}
