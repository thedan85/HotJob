using hotjob.Repositories.Employer;
using hotjob.Services.Common;

namespace hotjob.Services.Employer;

/// <summary>Shared employer resolution: valid login + Active membership + Approved company. Company scoping uses CompanyProfileId.</summary>
internal static class EmployerGuard
{
    public static async Task<ServiceResult<global::hotjob.Models.Users.Employer>> RequireActiveAsync(
        IApplicantRepository repo,
        string? userId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(userId))
            return ServiceResult<global::hotjob.Models.Users.Employer>.Fail(ServiceErrorType.Unauthorized, "Authentication required.");

        var employer = await repo.GetEmployerByUserIdAsync(userId, cancellationToken);
        if (employer is null)
            return ServiceResult<global::hotjob.Models.Users.Employer>.Fail(ServiceErrorType.Unauthorized, "Employer profile not found.");
        if (employer.MembershipStatus != global::hotjob.Models.Users.MembershipStatus.Active)
        {
            var message = employer.MembershipStatus switch
            {
                global::hotjob.Models.Users.MembershipStatus.Pending => "Employer membership is awaiting approval.",
                global::hotjob.Models.Users.MembershipStatus.Rejected => "Employer membership was rejected.",
                _ => "Employer membership is not active."
            };
            return ServiceResult<global::hotjob.Models.Users.Employer>.Fail(ServiceErrorType.Unauthorized, message);
        }
        // Admin soft-deactivation of the employer suspends every employer action.
        if (!employer.IsActive)
            return ServiceResult<global::hotjob.Models.Users.Employer>.Fail(ServiceErrorType.Unauthorized, "Employer membership is suspended.");
        if (employer.Company?.IsActive != true)
            return ServiceResult<global::hotjob.Models.Users.Employer>.Fail(ServiceErrorType.Unauthorized, "This employer account or its company has been deactivated by an administrator.");
        // ponytail: Approved-company gate for ATS too — a Rejected/Pending company keeps its data but loses all employer actions.
        if (employer.Company?.Status != global::hotjob.Models.Users.CompanyStatus.Approved)
        {
            var message = employer.Company?.Status switch
            {
                global::hotjob.Models.Users.CompanyStatus.Pending => "Company is awaiting approval.",
                global::hotjob.Models.Users.CompanyStatus.Rejected => "Company was rejected.",
                _ => "Employer membership is not active or the company is not approved."
            };
            return ServiceResult<global::hotjob.Models.Users.Employer>.Fail(ServiceErrorType.Unauthorized, message);
        }

        return ServiceResult<global::hotjob.Models.Users.Employer>.Ok(employer);
    }
}
