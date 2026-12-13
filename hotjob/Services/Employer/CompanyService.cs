using System.ComponentModel.DataAnnotations;
using hotjob.Data;
using hotjob.DTOs.Employer;
using hotjob.Models;
using hotjob.Models.Users;
using hotjob.Services.Common;
using hotjob.Services.Notifications;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace hotjob.Services.Employer;

/// <summary>Company profile and team member management backed by EF Core.</summary>
/// <param name="db">Application database context.</param>
/// <param name="logger">Logger for company mutations.</param>
/// <param name="timeProvider">Clock for notification timestamps.</param>
/// <param name="broadcaster">Optional push after a committed decision.</param>
public sealed class CompanyService(
    ApplicationDbContext db,
    ILogger<CompanyService> logger,
    TimeProvider timeProvider,
    INotificationBroadcaster? broadcaster = null) : ICompanyService
{
    public async Task<ServiceResult<CompanyPageResponse>> GetPageAsync(
        string? userId,
        CancellationToken cancellationToken = default)
    {
        var caller = await RequireActiveAsync(userId, cancellationToken);
        if (!caller.Success)
            return ServiceResult<CompanyPageResponse>.Fail(caller.ErrorType!.Value, caller.Errors);

        var company = await db.CompanyProfiles
            .AsNoTracking()
            .Include(c => c.Employers).ThenInclude(e => e.User)
            .SingleOrDefaultAsync(c => c.Id == caller.Data!.CompanyProfileId, cancellationToken);
        if (company is null)
            return ServiceResult<CompanyPageResponse>.Fail(ServiceErrorType.NotFound, "Company not found.");

        var callerData = caller.Data!;
        return ServiceResult<CompanyPageResponse>.Ok(new CompanyPageResponse
        {
            Company = ToDetail(company),
            Members = company.Employers
                .Where(e => e.MembershipStatus != MembershipStatus.Rejected
                    && (callerData.IsOwner || e.MembershipStatus == MembershipStatus.Active))
                .OrderByDescending(e => e.IsOwner)
                .ThenBy(e => e.FullName)
                .Select(e => ToMember(e, includeEmail: callerData.IsOwner || e.MembershipStatus == MembershipStatus.Active))
                .ToArray(),
            IsOwner = callerData.IsOwner
        });
    }

    public async Task<ServiceResult<CompanyDetailResponse>> UpdateAsync(
        string? userId,
        UpdateCompanyRequest request,
        CancellationToken cancellationToken = default)
    {
        var owner = await RequireOwnerAsync(userId, cancellationToken);
        if (!owner.Success)
            return ServiceResult<CompanyDetailResponse>.Fail(owner.ErrorType!.Value, owner.Errors);

        var errors = Validate(request);
        if (errors.Count > 0)
            return ServiceResult<CompanyDetailResponse>.Fail(ServiceErrorType.Validation, errors);

        var company = await db.CompanyProfiles
            .SingleOrDefaultAsync(c => c.Id == owner.Data!.CompanyProfileId, cancellationToken);
        if (company is null)
            return ServiceResult<CompanyDetailResponse>.Fail(ServiceErrorType.NotFound, "Company not found.");

        var originalProfile = (company.Website, company.Industry, company.Location, company.Scale, company.Description);
        if (request.Website is not null) company.Website = NullIfWhiteSpace(request.Website);
        if (request.Industry is not null) company.Industry = NullIfWhiteSpace(request.Industry);
        if (request.Location is not null) company.Location = NullIfWhiteSpace(request.Location);
        if (request.Scale.HasValue) company.Scale = request.Scale;
        if (request.Description is not null) company.Description = NullIfWhiteSpace(request.Description);

        // Content an admin approved needs a fresh review once the owner changes it.
        if (company.Status == CompanyStatus.Approved
            && originalProfile != (company.Website, company.Industry, company.Location, company.Scale, company.Description))
            company.Status = CompanyStatus.Pending;

        await db.SaveChangesAsync(cancellationToken);
        logger.LogInformation("Company owner {UserId} updated company {CompanyId}.", userId, company.Id);
        return ServiceResult<CompanyDetailResponse>.Ok(ToDetail(company));
    }

    public async Task<ServiceResult<CompanyMemberDto>> ApproveMemberAsync(
        string? userId,
        int memberId,
        CancellationToken cancellationToken = default) =>
        await TransitionMemberAsync(userId, memberId, MembershipStatus.Active, cancellationToken);

    public async Task<ServiceResult<CompanyMemberDto>> RejectMemberAsync(
        string? userId,
        int memberId,
        CancellationToken cancellationToken = default) =>
        await TransitionMemberAsync(userId, memberId, MembershipStatus.Rejected, cancellationToken);

    public async Task<ServiceResult<CompanyMemberDto>> RemoveMemberAsync(
        string? userId,
        int memberId,
        CancellationToken cancellationToken = default)
    {
        var owner = await RequireOwnerAsync(userId, cancellationToken);
        if (!owner.Success)
            return ServiceResult<CompanyMemberDto>.Fail(owner.ErrorType!.Value, owner.Errors);

        var ownerData = owner.Data!;
        var member = await FindMemberAsync(ownerData, memberId, cancellationToken);
        if (member is null)
            return ServiceResult<CompanyMemberDto>.Fail(ServiceErrorType.NotFound, "Member not found.");
        if (member.IsOwner || member.Id == ownerData.Id)
            return ServiceResult<CompanyMemberDto>.Fail(
                ServiceErrorType.Conflict, "The company owner cannot be removed. Transfer ownership to another member first.");
        if (member.MembershipStatus != MembershipStatus.Active)
            return ServiceResult<CompanyMemberDto>.Fail(
                ServiceErrorType.Conflict, "Only active members can be removed.");

        var companyName = await CompanyNameAsync(ownerData.CompanyProfileId, cancellationToken);
        var now = timeProvider.GetUtcNow().UtcDateTime;
        DetachTrackedMember(memberId);

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        Notification? note = null;
        try
        {
            var updated = await db.Employers
                .Where(e => e.Id == memberId
                    && e.CompanyProfileId == ownerData.CompanyProfileId
                    && e.MembershipStatus == MembershipStatus.Active
                    && e.IsActive == member.IsActive)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(e => e.MembershipStatus, MembershipStatus.Rejected)
                    .SetProperty(e => e.IsActive, false)
                    .SetProperty(e => e.DeactivatedAt, now)
                    .SetProperty(e => e.DeactivatedByAdminId, userId)
                    .SetProperty(e => e.DeactivationReason, "Removed by the company owner."),
                    cancellationToken);
            if (updated == 0)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                return ServiceResult<CompanyMemberDto>.Fail(
                    ServiceErrorType.Conflict, "Membership changed concurrently.");
            }

            if (await db.Users.AsNoTracking()
                    .AnyAsync(u => u.Id == member.UserId && u.IsActive, cancellationToken))
            {
                note = new Notification
                {
                    UserId = member.UserId,
                    Title = NotificationText.Title($"Membership for '{companyName}' removed"),
                    Content = NotificationText.Content($"Your membership for '{companyName}' was removed by the company owner."),
                    Kind = NotificationKinds.MembershipRejected,
                    IsRead = false,
                    CreatedAt = now
                };
                db.Notifications.Add(note);
            }

            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch
        {
            if (note is not null)
                db.Entry(note).State = EntityState.Detached;
            throw;
        }

        if (note is not null && broadcaster is not null)
            await broadcaster.NotifyAsync(note.UserId, note.Title, cancellationToken);

        member.MembershipStatus = MembershipStatus.Rejected;
        member.IsActive = false;
        logger.LogInformation("Company owner {UserId} removed member {MemberId}.", userId, memberId);
        return ServiceResult<CompanyMemberDto>.Ok(ToMember(member));
    }

    public async Task<ServiceResult<CompanyMemberDto>> TransferOwnershipAsync(
        string? userId,
        int memberId,
        CancellationToken cancellationToken = default)
    {
        var owner = await RequireOwnerAsync(userId, cancellationToken);
        if (!owner.Success)
            return ServiceResult<CompanyMemberDto>.Fail(owner.ErrorType!.Value, owner.Errors);

        var ownerData = owner.Data!;
        var member = await FindMemberAsync(ownerData, memberId, cancellationToken);
        if (member is null)
            return ServiceResult<CompanyMemberDto>.Fail(ServiceErrorType.NotFound, "Member not found.");
        if (member.IsOwner || member.Id == ownerData.Id)
            return ServiceResult<CompanyMemberDto>.Fail(
                ServiceErrorType.Conflict, "Ownership can only be transferred to an active non-owner member.");
        if (member.MembershipStatus != MembershipStatus.Active || !member.IsActive)
            return ServiceResult<CompanyMemberDto>.Fail(
                ServiceErrorType.Conflict, "Only an active member can receive ownership.");

        var companyName = await CompanyNameAsync(ownerData.CompanyProfileId, cancellationToken);
        var now = timeProvider.GetUtcNow().UtcDateTime;
        DetachTrackedMember(memberId);
        DetachTrackedMember(ownerData.Id);

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var notes = new List<Notification>();
        try
        {
            var updatedTarget = await db.Employers
                .Where(e => e.Id == memberId
                    && e.CompanyProfileId == ownerData.CompanyProfileId
                    && e.MembershipStatus == MembershipStatus.Active
                    && e.IsOwner == false)
                .ExecuteUpdateAsync(
                    setters => setters.SetProperty(e => e.IsOwner, true),
                    cancellationToken);
            if (updatedTarget == 0)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                return ServiceResult<CompanyMemberDto>.Fail(
                    ServiceErrorType.Conflict, "Membership changed concurrently.");
            }

            var updatedOwner = await db.Employers
                .Where(e => e.Id == ownerData.Id
                    && e.CompanyProfileId == ownerData.CompanyProfileId
                    && e.IsOwner)
                .ExecuteUpdateAsync(
                    setters => setters.SetProperty(e => e.IsOwner, false),
                    cancellationToken);
            if (updatedOwner == 0)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                return ServiceResult<CompanyMemberDto>.Fail(
                    ServiceErrorType.Conflict, "Membership changed concurrently.");
            }

            if (await db.Users.AsNoTracking()
                    .AnyAsync(u => u.Id == member.UserId && u.IsActive, cancellationToken))
            {
                notes.Add(new Notification
                {
                    UserId = member.UserId,
                    Title = NotificationText.Title($"Ownership of '{companyName}' transferred to you"),
                    Content = NotificationText.Content($"You are now the owner of '{companyName}'. You can manage its profile, postings and team."),
                    Kind = NotificationKinds.MembershipTransferred,
                    IsRead = false,
                    CreatedAt = now
                });
            }

            if (await db.Users.AsNoTracking()
                    .AnyAsync(u => u.Id == ownerData.UserId && u.IsActive, cancellationToken))
            {
                notes.Add(new Notification
                {
                    UserId = ownerData.UserId,
                    Title = NotificationText.Title($"Ownership of '{companyName}' transferred"),
                    Content = NotificationText.Content($"You transferred ownership of '{companyName}' to {member.FullName}."),
                    Kind = NotificationKinds.MembershipTransferred,
                    IsRead = false,
                    CreatedAt = now
                });
            }

            db.Notifications.AddRange(notes);
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch
        {
            foreach (var note in notes)
                db.Entry(note).State = EntityState.Detached;
            throw;
        }

        if (broadcaster is not null)
        {
            foreach (var note in notes)
                await broadcaster.NotifyAsync(note.UserId, note.Title, cancellationToken);
        }

        member.IsOwner = true;
        logger.LogInformation("Company owner {UserId} transferred ownership to member {MemberId}.", userId, memberId);
        return ServiceResult<CompanyMemberDto>.Ok(ToMember(member));
    }

    private Task<global::hotjob.Models.Users.Employer?> FindMemberAsync(
        global::hotjob.Models.Users.Employer owner,
        int memberId,
        CancellationToken cancellationToken) =>
        db.Employers
            .AsNoTracking()
            .Include(e => e.User)
            .SingleOrDefaultAsync(
                e => e.Id == memberId && e.CompanyProfileId == owner.CompanyProfileId,
                cancellationToken);

    private Task<string> CompanyNameAsync(int companyProfileId, CancellationToken cancellationToken) =>
        db.CompanyProfiles
            .AsNoTracking()
            .Where(c => c.Id == companyProfileId)
            .Select(c => c.CompanyName)
            .SingleAsync(cancellationToken);

    private void DetachTrackedMember(int memberId)
    {
        var tracked = db.ChangeTracker.Entries<global::hotjob.Models.Users.Employer>()
            .FirstOrDefault(entry => entry.Entity.Id == memberId);
        if (tracked is not null)
            tracked.State = EntityState.Detached;
    }

    private async Task<ServiceResult<CompanyMemberDto>> TransitionMemberAsync(
        string? userId,
        int memberId,
        MembershipStatus target,
        CancellationToken cancellationToken)
    {
        var owner = await RequireOwnerAsync(userId, cancellationToken, addingMember: target == MembershipStatus.Active);
        if (!owner.Success)
            return ServiceResult<CompanyMemberDto>.Fail(owner.ErrorType!.Value, owner.Errors);

        var ownerData = owner.Data!;
        var member = await db.Employers
            .AsNoTracking()
            .Include(e => e.User)
            .SingleOrDefaultAsync(
                e => e.Id == memberId && e.CompanyProfileId == ownerData.CompanyProfileId,
                cancellationToken);
        if (member is null)
            return ServiceResult<CompanyMemberDto>.Fail(ServiceErrorType.NotFound, "Member not found.");
        if (member.IsOwner || member.Id == ownerData.Id)
            return ServiceResult<CompanyMemberDto>.Fail(
                ServiceErrorType.Conflict, "Only pending members can be approved/rejected.");
        if (member.MembershipStatus != MembershipStatus.Pending)
            return ServiceResult<CompanyMemberDto>.Fail(
                ServiceErrorType.Conflict, "Only pending members can be approved/rejected.");
        if (target == MembershipStatus.Active && !member.IsActive)
            return ServiceResult<CompanyMemberDto>.Fail(
                ServiceErrorType.Conflict, "Member is deactivated; reactivate before approving.");

        var originalStatus = member.MembershipStatus;
        var originalActive = member.IsActive;
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var companyName = await db.CompanyProfiles
            .AsNoTracking()
            .Where(c => c.Id == member.CompanyProfileId)
            .Select(c => c.CompanyName)
            .SingleAsync(cancellationToken);
        var verb = target == MembershipStatus.Active ? "approved" : "rejected";
        var title = NotificationText.Title($"Membership for '{companyName}' {verb}");
        var content = NotificationText.Content($"Your membership for '{companyName}' was {verb}.");
        var kind = target == MembershipStatus.Active
            ? NotificationKinds.MembershipApproved
            : NotificationKinds.MembershipRejected;

        // A caller may already track this member with stale values. Detach only that
        // entry so its later SaveChanges cannot overwrite the guarded write.
        var trackedMember = db.ChangeTracker.Entries<global::hotjob.Models.Users.Employer>()
            .FirstOrDefault(entry => entry.Entity.Id == memberId);
        if (trackedMember is not null)
            trackedMember.State = EntityState.Detached;

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        Notification? note = null;
        try
        {
            var updated = await db.Employers
                .Where(e => e.Id == memberId
                    && e.CompanyProfileId == ownerData.CompanyProfileId
                    && e.MembershipStatus == originalStatus
                    && e.IsActive == originalActive)
                .ExecuteUpdateAsync(
                    setters => setters.SetProperty(e => e.MembershipStatus, target),
                    cancellationToken);
            if (updated == 0)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                return ServiceResult<CompanyMemberDto>.Fail(
                    ServiceErrorType.Conflict, "Membership changed concurrently.");
            }

            // The affected user stays the recipient even when this profile is inactive.
            if (await db.Users.AsNoTracking()
                    .AnyAsync(u => u.Id == member.UserId && u.IsActive, cancellationToken))
            {
                note = new Notification
                {
                    UserId = member.UserId,
                    Title = title,
                    Content = content,
                    Kind = kind,
                    IsRead = false,
                    CreatedAt = now
                };
                db.Notifications.Add(note);
            }

            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch
        {
            // Only this operation's added row is removed; unrelated tracking survives.
            if (note is not null)
                db.Entry(note).State = EntityState.Detached;
            throw;
        }

        if (note is not null && broadcaster is not null)
            await broadcaster.NotifyAsync(note.UserId, title, cancellationToken);

        member.MembershipStatus = target;
        logger.LogInformation("Company owner {UserId} moved member {MemberId} to {Status}.", userId, memberId, target);
        return ServiceResult<CompanyMemberDto>.Ok(ToMember(member));
    }

    private async Task<ServiceResult<global::hotjob.Models.Users.Employer>> RequireActiveAsync(
        string? userId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(userId))
            return ServiceResult<global::hotjob.Models.Users.Employer>.Fail(ServiceErrorType.Unauthorized, "Authentication required.");

        var employer = await db.Employers
            .AsNoTracking()
            .Include(e => e.Company)
            .SingleOrDefaultAsync(e => e.UserId == userId, cancellationToken);
        if (employer is null
            || employer.MembershipStatus != MembershipStatus.Active
            || !employer.IsActive
            || employer.Company?.IsActive != true
            || employer.Company?.Status != CompanyStatus.Approved)
            return ServiceResult<global::hotjob.Models.Users.Employer>.Fail(ServiceErrorType.Unauthorized, "Employer membership is not active.");

        return ServiceResult<global::hotjob.Models.Users.Employer>.Ok(employer);
    }

    /// <summary>
    /// The owner, for a change to the company or its team. Admin decisions bind the owner too: a
    /// deactivated owner or a suspended company changes nothing, and a rejected company takes no new
    /// members (it can still fix its profile to be reviewed again).
    /// </summary>
    private async Task<ServiceResult<global::hotjob.Models.Users.Employer>> RequireOwnerAsync(
        string? userId,
        CancellationToken cancellationToken,
        bool addingMember = false)
    {
        // Writes keep the narrower gate above: a Pending/Rejected company owner may still fix the
        // profile (and a Pending one may queue members), so approval is not required here.
        if (string.IsNullOrWhiteSpace(userId))
            return ServiceResult<global::hotjob.Models.Users.Employer>.Fail(ServiceErrorType.Unauthorized, "Authentication required.");

        var owner = await db.Employers
            .AsNoTracking()
            .SingleOrDefaultAsync(e => e.UserId == userId, cancellationToken);
        if (owner is null || owner.MembershipStatus != MembershipStatus.Active)
            return ServiceResult<global::hotjob.Models.Users.Employer>.Fail(ServiceErrorType.Unauthorized, "Employer membership is not active.");
        if (!owner.IsOwner)
            return ServiceResult<global::hotjob.Models.Users.Employer>.Fail(ServiceErrorType.Unauthorized, "Only the company owner can do this.");

        var company = await db.CompanyProfiles
            .AsNoTracking()
            .Where(c => c.Id == owner.CompanyProfileId)
            .Select(c => new { c.IsActive, c.Status })
            .SingleOrDefaultAsync(cancellationToken);
        if (!owner.IsActive || company is not { IsActive: true })
        {
            return ServiceResult<global::hotjob.Models.Users.Employer>.Fail(
                ServiceErrorType.Unauthorized, "This employer account or its company has been deactivated by an administrator.");
        }

        if (addingMember && company.Status == CompanyStatus.Rejected)
            return ServiceResult<global::hotjob.Models.Users.Employer>.Fail(ServiceErrorType.Conflict, "A rejected company cannot add members.");

        return ServiceResult<global::hotjob.Models.Users.Employer>.Ok(owner);
    }

    private static IReadOnlyList<string> Validate(UpdateCompanyRequest? request)
    {
        if (request is null)
            return ["Company data is required."];

        var results = new List<ValidationResult>();
        Validator.TryValidateObject(request, new ValidationContext(request), results, true);
        var errors = results
            .SelectMany(r => r.ErrorMessage is null ? [] : new[] { r.ErrorMessage })
            .ToList();
        if (request.Scale.HasValue && !Enum.IsDefined(request.Scale.Value))
            errors.Add("Invalid company scale.");
        return errors.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static string? NullIfWhiteSpace(string value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static CompanyDetailResponse ToDetail(CompanyProfile company) => new()
    {
        Id = company.Id,
        CompanyName = company.CompanyName,
        Website = company.Website,
        Industry = company.Industry,
        Location = company.Location,
        Scale = company.Scale,
        Description = company.Description,
        Status = company.Status
    };

    private static CompanyMemberDto ToMember(global::hotjob.Models.Users.Employer employer, bool includeEmail = true) => new()
    {
        Id = employer.Id,
        FullName = employer.FullName,
        Position = employer.Position,
        Email = includeEmail ? employer.User?.Email : null,
        IsOwner = employer.IsOwner,
        MembershipStatus = employer.MembershipStatus
    };
}
