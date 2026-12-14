using System.ComponentModel.DataAnnotations;
using hotjob.Data;
using hotjob.DTOs.Authentication;
using hotjob.Models;
using hotjob.Models.Application;
using hotjob.Models.Users;
using hotjob.Services.Admin;
using hotjob.Services.Authentication;
using hotjob.Services.Common;
using hotjob.Services.Account.EmailVerification;
using hotjob.Services.Email;
using hotjob.Services.Job;
using hotjob.Services.Notifications;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace hotjob.Services.Account;

public sealed class AccountService(
    UserManager<ApplicationUser> userManager,
    RoleManager<IdentityRole> roleManager,
    ApplicationDbContext dbContext,
    IAuthService authService,
    ILogger<AccountService> logger,
    RegistrationVerificationDelivery? verificationDelivery = null,
    IEmailSender? emailSender = null,
    TimeProvider? timeProvider = null,
    INotificationBroadcaster? broadcaster = null) : IAccountService
{
    public async Task<ServiceResult<RegisteredAccountResponse>> RegisterAsync(
        RegisterAccountRequest request,
        CancellationToken cancellationToken = default)
    {
        var validationErrors = ValidateRequest(request);
        if (validationErrors.Count > 0)
        {
            return ServiceResult<RegisteredAccountResponse>.Fail(ServiceErrorType.Validation, validationErrors);
        }

        if (await userManager.FindByEmailAsync(request.Email.Trim()) is { } existingUser)
        {
            // Generic accepted response: no enumeration oracle. The existing
            // address gets a sign-in notice instead.
            return await ExistingAccountResponseAsync(existingUser, request, cancellationToken);
        }

        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            var user = new ApplicationUser
            {
                UserName = request.Email.Trim(),
                Email = request.Email.Trim(),
                EmailConfirmed = false,
                IsActive = true
            };

            var createResult = await userManager.CreateAsync(user, request.Password);
            if (!createResult.Succeeded)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                if (createResult.Errors.Any(error => error.Code is "DuplicateUserName" or "DuplicateEmail")
                    && await userManager.FindByEmailAsync(request.Email.Trim()) is { } racedUser)
                {
                    return await ExistingAccountResponseAsync(racedUser, request, cancellationToken);
                }
                return IdentityFailure(createResult);
            }

            if (request.AccountType == AccountType.Candidate)
            {
                dbContext.Candidates.Add(new global::hotjob.Models.Users.Candidate
                {
                    UserId = user.Id,
                    FullName = request.FullName.Trim()
                });

                var roleResult = await AddRoleAsync(user, AppRoles.Candidate);
                if (!roleResult.Succeeded)
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                    return IdentityFailure(roleResult);
                }
            }
            else
            {
                var employerResult = await AddEmployerProfileAsync(
                    user, request.FullName, request.Position,
                    request.CompanyProfileId, request.CompanyName, cancellationToken);
                if (!employerResult.Success)
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                    return ServiceResult<RegisteredAccountResponse>.Fail(
                        employerResult.ErrorType!.Value,
                        employerResult.Errors);
                }

                var roleResult = await AddRoleAsync(user, AppRoles.Employer);
                if (!roleResult.Succeeded)
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                    return IdentityFailure(roleResult);
                }
            }

            await dbContext.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            var sent = verificationDelivery is not null &&
                await verificationDelivery.SendAsync(user.Id, CancellationToken.None);
            // CompanyProfileId is suppressed on both paths: a fresh registration
            // returns null exactly like the duplicate path, so the field
            // cannot distinguish registered from unregistered emails. Callers
            // get the real id from the profile after sign-in.
            return ServiceResult<RegisteredAccountResponse>.Ok(
                ToResponse(user, request.AccountType == AccountType.Employer, null)
                    with { VerificationEmailSent = sent });
        }
        catch (DbUpdateException exception)
        {
            await transaction.RollbackAsync(cancellationToken);
            logger.LogWarning(exception, "Registration database conflict for {Email}.", request.Email);
            // A concurrent registration of this email may have committed while
            // this transaction ran: answer exactly like the sequential duplicate
            // path, or the Conflict below leaks that the email exists.
            if (IsUniqueConstraintViolation(exception)
                && await userManager.FindByEmailAsync(request.Email.Trim()) is { } racedUser)
            {
                return await ExistingAccountResponseAsync(racedUser, request, cancellationToken);
            }

            return ServiceResult<RegisteredAccountResponse>.Fail(
                IsUniqueConstraintViolation(exception) ? ServiceErrorType.Conflict : ServiceErrorType.Validation,
                IsUniqueConstraintViolation(exception)
                    ? "An account or company with the supplied details already exists."
                    : "The account could not be created.");
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await transaction.RollbackAsync(cancellationToken);
            logger.LogError(exception, "Registration failed for {Email}.", request.Email);
            throw;
        }
    }

    private async Task<ServiceResult<RegisteredAccountResponse>> ExistingAccountResponseAsync(
        ApplicationUser existingUser, RegisterAccountRequest request, CancellationToken cancellationToken)
    {
        // One dummy PBKDF2 hash, matching the fresh CreateAsync cost, so the
        // duplicate path is timing-indistinguishable from a fresh registration.
        (userManager.PasswordHasher ?? new PasswordHasher<ApplicationUser>())
            .HashPassword(new ApplicationUser(), request.Password);
        var sent = false;
        if (emailSender is not null && !string.IsNullOrWhiteSpace(existingUser.Email))
        {
            try
            {
                await emailSender.SendAsync(existingUser.Email,
                    "Your HotJob account",
                    "<p>An account with this email address already exists. "
                    + "Sign in, or reset your password if you have forgotten it.</p>", cancellationToken);
                sent = true;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception exception)
            {
                logger.LogWarning("Existing-account notice delivery failed ({FailureType}).", exception.GetType().Name);
            }
        }

        // Built from the request only: never expose the existing account's id,
        // profile type or company to an unauthenticated caller. The UserId is a
        // fresh random Guid so it is format-indistinguishable from a real one.
        var response = new RegisteredAccountResponse(
            Guid.NewGuid().ToString(),
            request.Email.Trim(),
            request.AccountType == AccountType.Candidate,
            request.AccountType == AccountType.Employer,
            null)
        {
            VerificationEmailSent = sent
        };
        return ServiceResult<RegisteredAccountResponse>.Ok(response);
    }

    public async Task<ServiceResult<ProfileResponse>> GetProfileAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        var user = await userManager.FindByIdAsync(userId);
        if (user is null)
            return ServiceResult<ProfileResponse>.Fail(ServiceErrorType.NotFound, "User not found.");
        if (!user.IsActive)
            return ServiceResult<ProfileResponse>.Fail(ServiceErrorType.Unauthorized, "Account is disabled.");

        var candidate = await dbContext.Candidates
            .FirstOrDefaultAsync(profile => profile.UserId == userId, cancellationToken);
        var employer = await dbContext.Employers
            .Include(profile => profile.Company)
            .FirstOrDefaultAsync(profile => profile.UserId == userId, cancellationToken);
        if (candidate is null && employer is null)
            return ServiceResult<ProfileResponse>.Fail(ServiceErrorType.NotFound, "Profile not found.");

        return ServiceResult<ProfileResponse>.Ok(ToProfileResponse(user, candidate, employer));
    }

    public async Task<ServiceResult<ProfileResponse>> UpdateProfileAsync(
        string userId,
        UpdateProfileRequest request,
        CancellationToken cancellationToken = default)
    {
        var validationErrors = ValidateProfileRequest(request);
        if (validationErrors.Count > 0)
            return ServiceResult<ProfileResponse>.Fail(ServiceErrorType.Validation, validationErrors);

        var user = await userManager.FindByIdAsync(userId);
        if (user is null)
            return ServiceResult<ProfileResponse>.Fail(ServiceErrorType.NotFound, "User not found.");
        if (!user.IsActive)
            return ServiceResult<ProfileResponse>.Fail(ServiceErrorType.Unauthorized, "Account is disabled.");

        var candidate = await dbContext.Candidates
            .FirstOrDefaultAsync(profile => profile.UserId == userId, cancellationToken);
        var employer = await dbContext.Employers
            .FirstOrDefaultAsync(profile => profile.UserId == userId, cancellationToken);
        if (candidate is null && employer is null)
            return ServiceResult<ProfileResponse>.Fail(ServiceErrorType.NotFound, "Profile not found.");

        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            if (candidate is not null)
                await LockCandidateRowAsync(candidate.Id, cancellationToken);
            if (await IsAccountUnavailableAsync(userId, cancellationToken))
            {
                await transaction.RollbackAsync(CancellationToken.None);
                return ServiceResult<ProfileResponse>.Fail(
                    ServiceErrorType.Conflict, "The profile could not be updated.");
            }

            // Retain Email in the request contract for older clients, but never
            // mutate account identity through a general profile update.
            if (request.Email is not null &&
                !string.Equals(user.Email, request.Email.Trim(), StringComparison.OrdinalIgnoreCase))
                return ServiceResult<ProfileResponse>.Fail(
                    ServiceErrorType.Validation, "Changing email is not available yet");

            if (candidate is not null)
            {
                if (request.FullName is not null) candidate.FullName = request.FullName.Trim();
                if (request.DateOfBirth.HasValue) candidate.DateOfBirth = request.DateOfBirth;
                if (request.Gender.HasValue) candidate.Gender = request.Gender;
                if (request.Address is not null) candidate.Address = NullIfWhiteSpace(request.Address);
                if (request.AvatarUrl is not null) candidate.AvatarUrl = NullIfWhiteSpace(request.AvatarUrl);
                if (request.GithubUrl is not null) candidate.GithubUrl = NullIfWhiteSpace(request.GithubUrl);
                if (request.LinkedInUrl is not null) candidate.LinkedInUrl = NullIfWhiteSpace(request.LinkedInUrl);
                if (request.Position is not null) candidate.Position = NullIfWhiteSpace(request.Position);
                if (request.Summary is not null) candidate.Summary = NullIfWhiteSpace(request.Summary);
                if (request.JobSeekingStatus is not null) candidate.JobSeekingStatus = NullIfWhiteSpace(request.JobSeekingStatus);
                if (request.PreferredWorkModel is not null) candidate.PreferredWorkModel = NullIfWhiteSpace(request.PreferredWorkModel);
                if (request.PreferredLocation is not null) candidate.PreferredLocation = NullIfWhiteSpace(request.PreferredLocation);
            }
            if (employer is not null)
            {
                if (request.FullName is not null) employer.FullName = request.FullName.Trim();
                if (request.Position is not null) employer.Position = NullIfWhiteSpace(request.Position);
            }

            await dbContext.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (DbUpdateException exception)
        {
            await transaction.RollbackAsync(CancellationToken.None);
            logger.LogWarning(exception, "Profile update database conflict for {UserId}.", userId);
            return ServiceResult<ProfileResponse>.Fail(
                IsUniqueConstraintViolation(exception) ? ServiceErrorType.Conflict : ServiceErrorType.Validation,
                "The profile could not be updated.");
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await transaction.RollbackAsync(CancellationToken.None);
            logger.LogError(exception, "Profile update failed for {UserId}.", userId);
            throw;
        }

        return await GetProfileAsync(userId, cancellationToken);
    }

    public async Task<ServiceResult> ChangePasswordAsync(
        string userId,
        ChangePasswordRequest request,
        CancellationToken cancellationToken = default)
    {
        var validationErrors = ValidatePasswordRequest(request);
        if (validationErrors.Count > 0)
            return ServiceResult.Fail(ServiceErrorType.Validation, validationErrors);

        if (string.Equals(request.NewPassword, request.CurrentPassword, StringComparison.Ordinal))
            return ServiceResult.Fail(ServiceErrorType.Validation, "New password must differ from your current password.");

        var user = await userManager.FindByIdAsync(userId);
        if (user is null)
            return ServiceResult.Fail(ServiceErrorType.NotFound, "User not found.");
        if (!user.IsActive)
            return ServiceResult.Fail(ServiceErrorType.Unauthorized, "Account is disabled.");
        if (await userManager.IsLockedOutAsync(user))
            return ServiceResult.Fail(ServiceErrorType.Unauthorized, "Account is temporarily locked. Try again later.");
        if (!await userManager.CheckPasswordAsync(user, request.CurrentPassword))
        {
            await userManager.AccessFailedAsync(user);
            return ServiceResult.Fail(ServiceErrorType.Unauthorized, "Current password is incorrect.");
        }

        await userManager.ResetAccessFailedCountAsync(user);
        var result = await userManager.ChangePasswordAsync(user, request.CurrentPassword, request.NewPassword);
        if (!result.Succeeded)
        {
            if (result.Errors.Any(error => error.Code is "PasswordMismatch" or "InvalidPassword"))
                return ServiceResult.Fail(ServiceErrorType.Unauthorized, "Current password is incorrect.");
            return ServiceResult.Fail(ServiceErrorType.Validation, result.Errors.Select(error => error.Description));
        }

        await authService.LogoutAsync(null, userId, cancellationToken);
        return ServiceResult.Ok();
    }

    public async Task<ServiceResult<ProfileResponse>> UpgradeToEmployerAsync(
        string userId,
        UpgradeToEmployerRequest request,
        CancellationToken cancellationToken = default)
    {
        var validationErrors = ValidateUpgradeRequest(request);
        if (validationErrors.Count > 0)
            return ServiceResult<ProfileResponse>.Fail(ServiceErrorType.Validation, validationErrors);

        var user = await userManager.FindByIdAsync(userId);
        if (user is null)
            return ServiceResult<ProfileResponse>.Fail(ServiceErrorType.NotFound, "User not found.");
        if (!user.IsActive)
            return ServiceResult<ProfileResponse>.Fail(ServiceErrorType.Unauthorized, "Account is disabled.");

        var candidateId = await dbContext.Candidates
            .Where(profile => profile.UserId == userId)
            .Select(profile => (int?)profile.Id)
            .FirstOrDefaultAsync(cancellationToken);

        var existingEmployer = await dbContext.Employers
            .FirstOrDefaultAsync(profile => profile.UserId == userId, cancellationToken);
        // Only an active membership in Active/Pending state blocks reuse. A
        // deactivated row (admin removal, owner removal or rejection) is reusable:
        // the unique UserId index forces in-place reuse and the audit entries stay
        // in the log even though the row's soft-delete fields are cleared.
        if (existingEmployer is { IsActive: true }
            && existingEmployer.MembershipStatus is MembershipStatus.Active or MembershipStatus.Pending)
            return ServiceResult<ProfileResponse>.Fail(ServiceErrorType.Conflict, "You are already an employer.");

        var withdrawalPushes = new List<(string UserId, string Title)>();
        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            if (candidateId.HasValue)
                await LockCandidateRowAsync(candidateId.Value, cancellationToken);
            if (await IsAccountUnavailableAsync(userId, cancellationToken))
            {
                await transaction.RollbackAsync(CancellationToken.None);
                return ServiceResult<ProfileResponse>.Fail(
                    ServiceErrorType.Conflict, "The account could not be upgraded to an employer.");
            }

            // A Rejected/inactive row is reused in place: the unique UserId
            // index prevents a second row, and its history/jobs stay intact.
            var employerResult = await AddEmployerProfileAsync(
                user, request.FullName, request.Position,
                request.CompanyProfileId, request.CompanyName, cancellationToken, existingEmployer);
            if (!employerResult.Success)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                return ServiceResult<ProfileResponse>.Fail(employerResult.ErrorType!.Value, employerResult.Errors);
            }

            if (!await userManager.IsInRoleAsync(user, AppRoles.Employer))
            {
                var roleResult = await AddRoleAsync(user, AppRoles.Employer);
                if (!roleResult.Succeeded)
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                    return ProfileIdentityFailure(roleResult);
                }
            }

            // Becoming an employer ends the job search: open applications are
            // withdrawn (Offered/closed outcomes keep theirs) and scheduled
            // interviews cancelled, mirroring candidate data erasure. The
            // candidate lock above serializes this against concurrent applies.
            if (candidateId.HasValue)
            {
                var now = (timeProvider ?? TimeProvider.System).GetUtcNow().UtcDateTime;
                var openStatuses = JobClosure.OpenStatuses.ToList();
                var openApplications = await dbContext.Applications
                    .Where(application => application.CandidateId == candidateId.Value && openStatuses.Contains(application.CurrentStatus))
                    .ToListAsync(cancellationToken);
                foreach (var application in openApplications)
                {
                    application.CurrentStatus = ApplicationStatus.Withdrawn;
                    dbContext.ApplicationStatusHistories.Add(new ApplicationStatusHistory
                    {
                        ApplicationId = application.Id,
                        Status = ApplicationStatus.Withdrawn,
                        ChangedByUserId = userId,
                        Notes = ApplicationHistoryNotes.CandidateBecameEmployer,
                        ChangedAt = now
                    });
                }

                if (openApplications.Count > 0)
                {
                    var openIds = openApplications.Select(application => application.Id).ToList();
                    await dbContext.Interviews
                        .Where(interview => openIds.Contains(interview.ApplicationId) && interview.Status == InterviewStatus.Scheduled)
                        .ExecuteUpdateAsync(setters => setters
                            .SetProperty(interview => interview.Status, InterviewStatus.Cancelled)
                            .SetProperty(interview => interview.Revision, interview => interview.Revision + 1), cancellationToken);

                    var withdrawnJobIds = openApplications.Select(application => application.JobPostingId).Distinct().ToList();
                    var withdrawnJobs = await dbContext.JobPostings
                        .AsNoTracking()
                        .Where(job => withdrawnJobIds.Contains(job.Id))
                        .Select(job => new { job.Id, job.Title, job.CompanyProfileId })
                        .ToListAsync(cancellationToken);
                    foreach (var withdrawnJob in withdrawnJobs)
                    {
                        var recipients = await CompanyMemberNotifier.ResolveCompanyRecipientIdsAsync(
                            dbContext, withdrawnJob.CompanyProfileId, cancellationToken);
                        foreach (var recipientId in recipients)
                        {
                            CompanyMemberNotifier.StageForUser(
                                dbContext,
                                recipientId,
                                NotificationKinds.ApplicationWithdrawn,
                                "Application withdrawn",
                                $"A candidate withdrew their application for \"{withdrawnJob.Title}\" because they became an employer.",
                                withdrawnJob.Id,
                                now);
                            withdrawalPushes.Add((recipientId, "Application withdrawn"));
                        }
                    }
                }
            }

            await dbContext.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (DbUpdateException exception)
        {
            await transaction.RollbackAsync(CancellationToken.None);
            logger.LogWarning(exception, "Employer upgrade database conflict for {UserId}.", userId);
            return ServiceResult<ProfileResponse>.Fail(
                IsUniqueConstraintViolation(exception) ? ServiceErrorType.Conflict : ServiceErrorType.Validation,
                "The account could not be upgraded to an employer.");
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await transaction.RollbackAsync(CancellationToken.None);
            logger.LogError(exception, "Employer upgrade failed for {UserId}.", userId);
            throw;
        }

        // Push withdrawal notices only after the commit; best-effort like every other notice.
        if (broadcaster is not null)
        {
            foreach (var (recipientId, title) in withdrawalPushes.Distinct())
            {
                try
                {
                    await broadcaster.NotifyAsync(recipientId, title, cancellationToken);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    logger.LogWarning(exception, "Could not push a withdrawal notice to user {UserId}.", recipientId);
                }
            }
        }

        return await GetProfileAsync(userId, cancellationToken);
    }

    // Same candidate touch-lock erasure takes first (candidate before every other
    // row): erasure either commits before this acquires - the recheck then sees the
    // placeholder - or waits behind this transaction, so no PII lands after erasure.
    private Task LockCandidateRowAsync(int candidateId, CancellationToken cancellationToken) =>
        dbContext.Candidates
            .Where(row => row.Id == candidateId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.FullName, row => row.FullName), cancellationToken);

    private async Task<bool> IsAccountUnavailableAsync(string userId, CancellationToken cancellationToken)
    {
        var current = await dbContext.Users
            .AsNoTracking()
            .Where(row => row.Id == userId)
            .Select(row => new { row.Email, row.IsActive })
            .FirstOrDefaultAsync(cancellationToken);
        return current is null
            || !current.IsActive
            || AdminPrivacyService.IsAnonymizedEmail(current.Email);
    }

    private static IReadOnlyList<string> ValidateUpgradeRequest(UpgradeToEmployerRequest? request)
    {
        if (request is null)
            return ["Upgrade data is required."];

        var results = new List<ValidationResult>();
        Validator.TryValidateObject(request, new ValidationContext(request), results, true);
        var errors = results.SelectMany(result => result.ErrorMessage is null ? [] : new[] { result.ErrorMessage }).ToList();

        if (string.IsNullOrWhiteSpace(request.FullName))
            errors.Add("Full name is required.");
        if (!request.CompanyProfileId.HasValue && string.IsNullOrWhiteSpace(request.CompanyName))
            errors.Add("Select an existing company or provide a company name.");
        if (request.CompanyProfileId.HasValue && !string.IsNullOrWhiteSpace(request.CompanyName))
            errors.Add("Provide either an existing company or a new company name, not both.");

        return errors.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private IReadOnlyList<string> ValidateProfileRequest(UpdateProfileRequest? request)
    {
        if (request is null)
            return ["Profile data is required."];
        var results = new List<ValidationResult>();
        Validator.TryValidateObject(request, new ValidationContext(request), results, true);
        var errors = results.SelectMany(result => result.ErrorMessage is null ? [] : new[] { result.ErrorMessage }).ToList();
        if (request.FullName is not null && string.IsNullOrWhiteSpace(request.FullName))
            errors.Add("Full name cannot be empty.");
        if (request.DateOfBirth > DateOnly.FromDateTime((timeProvider ?? TimeProvider.System).GetUtcNow().UtcDateTime))
            errors.Add("Date of birth cannot be in the future.");
        return errors.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static IReadOnlyList<string> ValidatePasswordRequest(ChangePasswordRequest? request)
    {
        if (request is null)
            return ["Password data is required."];
        var results = new List<ValidationResult>();
        Validator.TryValidateObject(request, new ValidationContext(request), results, true);
        return results.SelectMany(result => result.ErrorMessage is null ? [] : new[] { result.ErrorMessage })
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static string? NullIfWhiteSpace(string value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static ServiceResult<ProfileResponse> ProfileIdentityFailure(IdentityResult result)
    {
        var errors = result.Errors.ToArray();
        var errorType = errors.Any(error => error.Code is "DuplicateUserName" or "DuplicateEmail")
            ? ServiceErrorType.Conflict
            : ServiceErrorType.Validation;
        return ServiceResult<ProfileResponse>.Fail(errorType, errors.Select(error => error.Description));
    }

    private static ProfileResponse ToProfileResponse(
        ApplicationUser user, global::hotjob.Models.Users.Candidate? candidate, global::hotjob.Models.Users.Employer? employer) =>
        new(
            user.Id,
            user.Email ?? string.Empty,
            user.EmailConfirmed,
            candidate is not null,
            employer is not null,
            candidate is null ? null : new CandidateProfileDto
            {
                FullName = candidate.FullName,
                DateOfBirth = candidate.DateOfBirth,
                Gender = candidate.Gender,
                Address = candidate.Address,
                AvatarUrl = candidate.AvatarUrl,
                GithubUrl = candidate.GithubUrl,
                LinkedInUrl = candidate.LinkedInUrl,
                Position = candidate.Position,
                Summary = candidate.Summary,
                JobSeekingStatus = candidate.JobSeekingStatus,
                PreferredWorkModel = candidate.PreferredWorkModel,
                PreferredLocation = candidate.PreferredLocation,
                IsDiscoverable = candidate.IsDiscoverable
            },
            employer is null ? null : new EmployerProfileDto
            {
                FullName = employer.FullName,
                Position = employer.Position,
                CompanyProfileId = employer.CompanyProfileId,
                CompanyName = employer.Company?.CompanyName,
                IsOwner = employer.IsOwner,
                IsActive = employer.IsActive,
                MembershipStatus = employer.MembershipStatus
            });

    private async Task<IdentityResult> AddRoleAsync(ApplicationUser user, string role)
    {
        if (!await roleManager.RoleExistsAsync(role))
        {
            var createRoleResult = await roleManager.CreateAsync(new IdentityRole(role));
            if (!createRoleResult.Succeeded)
            {
                return createRoleResult;
            }
        }

        return await userManager.AddToRoleAsync(user, role);
    }

    private async Task<ServiceResult<int>> AddEmployerProfileAsync(
        ApplicationUser user,
        string fullName,
        string? position,
        int? companyProfileId,
        string? companyName,
        CancellationToken cancellationToken,
        global::hotjob.Models.Users.Employer? existingEmployer = null)
    {
        CompanyProfile? company = null;
        var isOwner = false;
        var membershipStatus = MembershipStatus.Pending;

        if (companyProfileId.HasValue)
        {
            company = await dbContext.CompanyProfiles
                .FirstOrDefaultAsync(
                    profile => profile.Id == companyProfileId.Value,
                    cancellationToken);

            if (company is null)
            {
                return ServiceResult<int>.Fail(ServiceErrorType.NotFound, "Company not found.");
            }

            if (company.Status != CompanyStatus.Approved || !company.IsActive)
            {
                return ServiceResult<int>.Fail(
                    ServiceErrorType.Conflict,
                    "The company is not available to join.");
            }
        }
        else if (!string.IsNullOrWhiteSpace(companyName))
        {
            var normalizedCompanyName = companyName.Trim();
            if (await dbContext.CompanyProfiles.AnyAsync(
                    profile => profile.CompanyName == normalizedCompanyName,
                    cancellationToken))
            {
                return ServiceResult<int>.Fail(
                    ServiceErrorType.Conflict,
                    "A company with this name already exists.");
            }

            company = new CompanyProfile
            {
                CompanyName = normalizedCompanyName,
                Status = CompanyStatus.Pending
            };
            dbContext.CompanyProfiles.Add(company);
            isOwner = true;
            membershipStatus = MembershipStatus.Active;
        }
        else
        {
            return ServiceResult<int>.Fail(
                ServiceErrorType.Validation,
                "Select an existing company or provide a company name.");
        }

        if (existingEmployer is not null)
        {
            existingEmployer.FullName = fullName.Trim();
            existingEmployer.Position = string.IsNullOrWhiteSpace(position) ? null : position.Trim();
            existingEmployer.Company = company;
            existingEmployer.IsOwner = isOwner;
            existingEmployer.MembershipStatus = membershipStatus;
            existingEmployer.IsActive = true;
            existingEmployer.DeactivatedAt = null;
            existingEmployer.DeactivatedByAdminId = null;
            existingEmployer.DeactivationReason = null;
            existingEmployer.JoinedAt = DateTime.UtcNow;
        }
        else
        {
            dbContext.Employers.Add(new global::hotjob.Models.Users.Employer
            {
                UserId = user.Id,
                FullName = fullName.Trim(),
                Position = string.IsNullOrWhiteSpace(position) ? null : position.Trim(),
                Company = company,
                IsOwner = isOwner,
                MembershipStatus = membershipStatus
            });
        }

        await dbContext.SaveChangesAsync(cancellationToken);
        return ServiceResult<int>.Ok(company.Id);
    }

    private static IReadOnlyList<string> ValidateRequest(RegisterAccountRequest? request)
    {
        if (request is null)
        {
            return ["Registration data is required."];
        }

        var validationResults = new List<ValidationResult>();
        Validator.TryValidateObject(
            request,
            new ValidationContext(request),
            validationResults,
            validateAllProperties: true);

        var errors = validationResults
            .SelectMany(result => result.ErrorMessage is null ? [] : new[] { result.ErrorMessage })
            .ToList();

        if (!Enum.IsDefined(request.AccountType))
        {
            errors.Add("A valid account type is required.");
        }

        if (request.AccountType == AccountType.Employer)
        {
            if (string.IsNullOrWhiteSpace(request.FullName))
            {
                errors.Add("Full name is required.");
            }

            if (!request.CompanyProfileId.HasValue && string.IsNullOrWhiteSpace(request.CompanyName))
            {
                errors.Add("Select an existing company or provide a company name.");
            }

            if (request.CompanyProfileId.HasValue && !string.IsNullOrWhiteSpace(request.CompanyName))
            {
                errors.Add("Provide either an existing company or a new company name, not both.");
            }
        }
        else if (string.IsNullOrWhiteSpace(request.FullName))
        {
            errors.Add("Full name is required.");
        }

        return errors.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static ServiceResult<RegisteredAccountResponse> IdentityFailure(IdentityResult result)
    {
        var errors = result.Errors.ToArray();
        var errorType = errors.Any(error =>
            error.Code is "DuplicateUserName" or "DuplicateEmail")
            ? ServiceErrorType.Conflict
            : ServiceErrorType.Validation;
        return ServiceResult<RegisteredAccountResponse>.Fail(
            errorType,
            errors.Select(error => error.Description));
    }

    private static bool IsUniqueConstraintViolation(DbUpdateException exception) =>
        exception.InnerException?.Message.Contains("Duplicate", StringComparison.OrdinalIgnoreCase) == true ||
        exception.InnerException?.Message.Contains("unique", StringComparison.OrdinalIgnoreCase) == true;

    private static RegisteredAccountResponse ToResponse(
        ApplicationUser user,
        bool hasEmployerProfile,
        int? companyProfileId) =>
        new(user.Id, user.Email!, !hasEmployerProfile, hasEmployerProfile, companyProfileId);
}
