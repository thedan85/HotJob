using System.Data.Common;
using hotjob.Data;
using hotjob.DTOs.Notifications;
using hotjob.Models;
using hotjob.Models.Admin;
using hotjob.Models.Users;
using hotjob.Services.Common;
using hotjob.Services.Notifications;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MySqlConnector;

namespace hotjob.Services.Admin;

/// <summary>
/// Claims a request key with a unique insert, fans out in the same transaction, then pushes
/// only after the commit is acknowledged. All writes use an isolated scope so a failed claim
/// can be cleared without touching entities tracked by the caller.
/// </summary>
public sealed class TransactionalAdminBroadcastService(
    IServiceScopeFactory scopes,
    IAdminAuditService auditService,
    TimeProvider timeProvider,
    INotificationBroadcaster broadcaster,
    ILogger<TransactionalAdminBroadcastService> logger) : IAdminBroadcastService
{
    private const int RecipientLimit = 10_000;
    private const int BatchSize = 500;
    private const int MaxTitleLength = 200;
    private const int MaxContentLength = 2000;

    public async Task<ServiceResult<BroadcastResultDto>> SendAsync(
        CreateBroadcastRequest request,
        CancellationToken cancellationToken = default)
    {
        // Capture identity once. A later circuit identity switch cannot reattribute this send.
        var actingAdminId = await ResolveActorIdAsync().ConfigureAwait(false);
        if (actingAdminId is null)
            return Unauthorized("An authenticated database administrator is required.");

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var actor = await db.Users.AsNoTracking()
            .FirstOrDefaultAsync(user => user.Id == actingAdminId, cancellationToken)
            .ConfigureAwait(false);
        if (actor is null || !actor.IsActive || string.IsNullOrWhiteSpace(actor.Email))
            return Unauthorized("An active administrator with an email is required.");

        var actorIsAdmin = await db.UserRoles
            .AnyAsync(
                link => link.UserId == actingAdminId
                    && db.Roles.Any(role => role.Id == link.RoleId && role.Name == AppRoles.Admin),
                cancellationToken)
            .ConfigureAwait(false);
        if (!actorIsAdmin)
            return Unauthorized("The acting user is not an administrator.");

        var (audience, title, content, validationError) = Normalize(request);
        if (validationError is not null)
            return Validation(validationError);

        if (TryParseCompanyAudience(audience, out var companyId)
            && !await db.CompanyProfiles.AnyAsync(company => company.Id == companyId, cancellationToken).ConfigureAwait(false))
            return ServiceResult<BroadcastResultDto>.Fail(ServiceErrorType.NotFound, "Company not found.");

        var createdAt = CanonicalizeUtc(timeProvider.GetUtcNow().UtcDateTime);
        var submission = new NotificationBroadcast
        {
            AdminUserId = actingAdminId,
            RequestId = request.RequestId,
            Audience = audience,
            Title = title,
            Content = content,
            CreatedAt = createdAt
        };

        List<string> recipients;
        IDbContextTransaction transaction;
        try
        {
            transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (IsClaimContention(exception))
        {
            return InFlightConflict();
        }

        await using (transaction)
        {
            db.NotificationBroadcasts.Add(submission);
            var collision = false;
            var contention = false;
            try
            {
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (DbUpdateException exception) when (IsClaimConflict(exception))
            {
                collision = true;
            }
            catch (Exception exception) when (IsClaimContention(exception))
            {
                contention = true;
            }

            // No fan-out has started; disposing the transaction rolls the failed claim back.
            if (contention)
                return InFlightConflict();

            if (collision)
            {
                // The failed unit of work belongs only to this scope; a clean scope replays.
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                return await ReplayAsync(
                    actingAdminId, request.RequestId, audience, title, content, cancellationToken)
                    .ConfigureAwait(false);
            }

            try
            {
                recipients = await SelectRecipientsAsync(db, audience, cancellationToken).ConfigureAwait(false);
                if (recipients.Count == 0)
                {
                    await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                    return Validation("No active recipients match this audience.");
                }

                if (recipients.Count > RecipientLimit)
                {
                    await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                    return Conflict($"Broadcast exceeds the {RecipientLimit} recipient limit.");
                }

                for (var offset = 0; offset < recipients.Count; offset += BatchSize)
                {
                    db.Notifications.AddRange(recipients
                        .Skip(offset)
                        .Take(BatchSize)
                        .Select(userId => new Notification
                        {
                            UserId = userId,
                            Title = title,
                            Content = content,
                            Kind = NotificationKinds.AdminBroadcast,
                            BroadcastId = submission.Id,
                            IsRead = false,
                            CreatedAt = createdAt
                        }));
                    await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                }

                submission.RecipientCount = recipients.Count;
                db.AdminAuditLogs.Add(new AdminAuditLog
                {
                    AdminUserId = actingAdminId,
                    AdminEmail = actor.Email!,
                    Action = AuditActions.NotificationBroadcast,
                    TargetType = AuditTargetTypes.NotificationBroadcast,
                    TargetId = submission.Id.ToString(),
                    Detail = $"Audience={audience}; Recipients={recipients.Count}; Submission={submission.Id}",
                    CreatedAt = createdAt
                });
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                throw;
            }

            try
            {
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                // The commit may have landed. Never claim rollback, never issue a new key, never push.
                logger.LogError(
                    exception,
                    "Broadcast commit acknowledgement lost for request {RequestId}; outcome unknown.",
                    request.RequestId);
                return Conflict("Broadcast outcome is unknown; retry with the same RequestId.");
            }
        }

        var result = new BroadcastResultDto(submission.Id, submission.RecipientCount, submission.CreatedAt);
        foreach (var userId in recipients)
        {
            try
            {
                await broadcaster.NotifyAsync(userId, title, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                // Best-effort invalidation after commit; it cannot change the persisted result.
                logger.LogWarning(
                    exception,
                    "Broadcast invalidation for user {UserId} failed after commit.",
                    userId);
            }
        }

        return ServiceResult<BroadcastResultDto>.Ok(result);
    }

    private async Task<ServiceResult<BroadcastResultDto>> ReplayAsync(
        string adminId,
        Guid requestId,
        string audience,
        string title,
        string content,
        CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var existing = await db.NotificationBroadcasts.AsNoTracking()
            .SingleOrDefaultAsync(
                submission => submission.AdminUserId == adminId && submission.RequestId == requestId,
                cancellationToken)
            .ConfigureAwait(false);

        if (existing is null)
            return Conflict("A broadcast with this RequestId is still in flight; retry later.");

        if (!string.Equals(existing.Audience, audience, StringComparison.Ordinal)
            || !string.Equals(existing.Title, title, StringComparison.Ordinal)
            || !string.Equals(existing.Content, content, StringComparison.Ordinal))
            return Conflict("This RequestId was already used with a different broadcast.");

        // A lost commit ack (or an interrupted first push) lands here on retry: re-push the
        // invalidation to the persisted recipients, best-effort like the fresh path.
        var recipientIds = await db.Notifications.AsNoTracking()
            .Where(notification => notification.BroadcastId == existing.Id)
            .Select(notification => notification.UserId)
            .Distinct()
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        foreach (var userId in recipientIds)
        {
            try
            {
                await broadcaster.NotifyAsync(userId, existing.Title, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                logger.LogWarning(
                    exception,
                    "Broadcast invalidation for user {UserId} failed on replay.", userId);
            }
        }

        return ServiceResult<BroadcastResultDto>.Ok(new BroadcastResultDto(
            existing.Id,
            existing.RecipientCount,
            DateTime.SpecifyKind(existing.CreatedAt, DateTimeKind.Utc)));
    }

    private async Task<string?> ResolveActorIdAsync()
    {
        try
        {
            return await auditService.GetRequiredAdminIdAsync().ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    public async Task<ServiceResult<int>> CountRecipientsAsync(
        string? audience,
        int? companyId,
        CancellationToken cancellationToken = default)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var (actingAdminId, _, unauthorizedMessage) = await ResolveActiveAdminAsync(db, cancellationToken).ConfigureAwait(false);
        if (actingAdminId is null)
            return ServiceResult<int>.Fail(ServiceErrorType.Unauthorized, unauthorizedMessage!);

        var (normalized, error) = NormalizeAudience(audience, companyId);
        if (error is not null)
            return ServiceResult<int>.Fail(ServiceErrorType.Validation, error);

        if (TryParseCompanyAudience(normalized, out var companyIdValue)
            && !await db.CompanyProfiles.AnyAsync(company => company.Id == companyIdValue, cancellationToken).ConfigureAwait(false))
            return ServiceResult<int>.Fail(ServiceErrorType.NotFound, "Company not found.");

        var recipients = await SelectRecipientsAsync(db, normalized, cancellationToken).ConfigureAwait(false);
        return ServiceResult<int>.Ok(recipients.Count);
    }

    private static (string Audience, string? Error) NormalizeAudience(string? audience, int? companyId)
    {
        if (audience == "Company")
        {
            return companyId is > 0
                ? ($"Company:{companyId.Value}", null)
                : (string.Empty, "CompanyId is required for a company broadcast.");
        }

        return audience is "All" or "Candidate" or "Employer"
            ? (audience, null)
            : (string.Empty, "Audience must be All, Candidate, Employer or Company.");
    }

    private static bool TryParseCompanyAudience(string audience, out int companyId)
    {
        companyId = 0;
        return audience.StartsWith("Company:", StringComparison.Ordinal)
            && int.TryParse(audience.AsSpan("Company:".Length), out companyId);
    }

    // Resolves the acting administrator once per operation: authenticated, active, with an
    // email, and holding the Admin role. The returned message is the Unauthorized text.
    private async Task<(string? AdminId, ApplicationUser? Actor, string? UnauthorizedMessage)> ResolveActiveAdminAsync(
        ApplicationDbContext db,
        CancellationToken cancellationToken)
    {
        var actingAdminId = await ResolveActorIdAsync().ConfigureAwait(false);
        if (actingAdminId is null)
            return (null, null, "An authenticated database administrator is required.");

        var actor = await db.Users.AsNoTracking()
            .FirstOrDefaultAsync(user => user.Id == actingAdminId, cancellationToken)
            .ConfigureAwait(false);
        if (actor is null || !actor.IsActive || string.IsNullOrWhiteSpace(actor.Email))
            return (null, null, "An active administrator with an email is required.");

        var actorIsAdmin = await db.UserRoles
            .AnyAsync(
                link => link.UserId == actingAdminId
                    && db.Roles.Any(role => role.Id == link.RoleId && role.Name == AppRoles.Admin),
                cancellationToken)
            .ConfigureAwait(false);
        return actorIsAdmin
            ? (actingAdminId, actor, null)
            : (null, null, "The acting user is not an administrator.");
    }

    private static async Task<List<string>> SelectRecipientsAsync(
        ApplicationDbContext db,
        string audience,
        CancellationToken cancellationToken)
    {
        IQueryable<string> query;
        if (TryParseCompanyAudience(audience, out var companyId))
        {
            query = db.Employers
                .Where(employer => employer.CompanyProfileId == companyId
                    && employer.MembershipStatus == MembershipStatus.Active
                    && employer.IsActive
                    && db.Users.Any(user => user.Id == employer.UserId && user.IsActive))
                .Select(employer => employer.UserId);
        }
        else
        {
            query = audience switch
            {
                // Spec: admins have no inbox, so All is Candidate + Employer role holders only.
                "All" => RoleRecipients(db, AppRoles.Candidate).Concat(RoleRecipients(db, AppRoles.Employer)),
                "Candidate" => RoleRecipients(db, AppRoles.Candidate),
                _ => RoleRecipients(db, AppRoles.Employer)
            };
        }

        return await query.Distinct()
            .Take(RecipientLimit + 1)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    private static IQueryable<string> RoleRecipients(ApplicationDbContext db, string role) =>
        from link in db.UserRoles
        join roleRow in db.Roles.Where(candidate => candidate.Name == role) on link.RoleId equals roleRow.Id
        join user in db.Users.Where(candidate => candidate.IsActive) on link.UserId equals user.Id
        select link.UserId;

    private static (string Audience, string Title, string Content, string? Error) Normalize(
        CreateBroadcastRequest? request)
    {
        if (request is null)
            return (string.Empty, string.Empty, string.Empty, "Broadcast data is required.");

        if (request.RequestId == Guid.Empty)
            return (string.Empty, string.Empty, string.Empty, "A valid RequestId is required.");

        var (audience, audienceError) = NormalizeAudience(request.Audience, request.CompanyId);
        if (audienceError is not null)
            return (string.Empty, string.Empty, string.Empty, audienceError);

        var title = request.Title?.Trim() ?? string.Empty;
        var content = request.Content?.Trim() ?? string.Empty;
        if (title.Length == 0 || title.Length > MaxTitleLength)
            return (string.Empty, string.Empty, string.Empty, "Title must be 1 to 200 characters.");
        if (content.Length == 0 || content.Length > MaxContentLength)
            return (string.Empty, string.Empty, string.Empty, "Content must be 1 to 2000 characters.");

        return (audience, title, content, null);
    }

    // datetime(6) storage cannot keep a seventh fractional digit; trim clock ticks once, in UTC.
    private static DateTime CanonicalizeUtc(DateTime value) =>
        new(value.Ticks - value.Ticks % 10, DateTimeKind.Utc);

    // Only the claim's own unique index counts as a replay; other storage errors must roll back.
    private static bool IsClaimConflict(DbUpdateException exception) =>
        exception.InnerException is MySqlException { ErrorCode: MySqlErrorCode.DuplicateKeyEntry }
        || exception.InnerException is DbException databaseException
            && databaseException.Message.Contains(
                "UNIQUE constraint failed: NotificationBroadcasts.AdminUserId",
                StringComparison.OrdinalIgnoreCase);

    // Claim-stage contention only. Pomelo can wrap the DbUpdateException in a transient-failure
    // InvalidOperationException, and a client timeout nests MySqlException codes, so inspect the
    // whole chain. QueryInterrupted alone is excluded: caller cancellation and unrelated query
    // aborts must keep their original outcome. DbException keeps SQLite test-only, not a dependency.
    private static bool IsClaimContention(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is MySqlException mySql)
            {
                if (mySql.ErrorCode is MySqlErrorCode.LockWaitTimeout
                    or MySqlErrorCode.LockDeadlock
                    or MySqlErrorCode.CommandTimeoutExpired)
                    return true;
                continue;
            }

            if (current is DbException databaseException && IsSqliteLockMessage(databaseException.Message))
                return true;
        }

        return false;
    }

    // SQLite BUSY/LOCKED result codes surface as SQLite Error 5/6 with these messages.
    private static bool IsSqliteLockMessage(string message) =>
        message.Contains("database is locked", StringComparison.OrdinalIgnoreCase)
        || message.Contains("database table is locked", StringComparison.OrdinalIgnoreCase)
        || message.Contains("database schema is locked", StringComparison.OrdinalIgnoreCase);

    private static ServiceResult<BroadcastResultDto> InFlightConflict() =>
        Conflict("A broadcast with this RequestId is still in flight; retry with the same RequestId.");

    private static ServiceResult<BroadcastResultDto> Unauthorized(string message) =>
        ServiceResult<BroadcastResultDto>.Fail(ServiceErrorType.Unauthorized, message);

    private static ServiceResult<BroadcastResultDto> Validation(string message) =>
        ServiceResult<BroadcastResultDto>.Fail(ServiceErrorType.Validation, message);

    private static ServiceResult<BroadcastResultDto> Conflict(string message) =>
        ServiceResult<BroadcastResultDto>.Fail(ServiceErrorType.Conflict, message);
}
