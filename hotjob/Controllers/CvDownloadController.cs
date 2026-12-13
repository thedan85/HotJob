using System.Security.Claims;
using hotjob.Data;
using hotjob.Models.Users;
using hotjob.Services.Authentication;
using hotjob.Services.Candidate;
using hotjob.Services.Common;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace hotjob.Controllers;

/// <summary>
/// Serves stored CV files only to the owning candidate, an employer with an
/// application referencing the file, or an administrator. The stored URL is
/// a file key into private storage outside wwwroot; a forwarded link without
/// a valid session token is rejected.
/// </summary>
[ApiController]
[AllowAnonymous]
public sealed class CvDownloadController(
    ApplicationDbContext dbContext,
    ICvFileStorage fileStorage,
    ITokenService tokenService) : ControllerBase
{
    [HttpGet("/uploads/cv/{candidateId:int}/{fileName}")]
    public async Task<IActionResult> Download(
        int candidateId,
        string fileName,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(fileName)
            || fileName.Contains('/', StringComparison.Ordinal)
            || fileName.Contains('\\', StringComparison.Ordinal)
            || fileName.Contains("..", StringComparison.Ordinal))
        {
            return NotFound();
        }

        var contentType = fileName.ToLowerInvariant() switch
        {
            var name when name.EndsWith(".pdf", StringComparison.Ordinal) => "application/pdf",
            var name when name.EndsWith(".docx", StringComparison.Ordinal) =>
                "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            var name when name.EndsWith(".doc", StringComparison.Ordinal) => "application/msword",
            _ => null
        };
        if (contentType is null)
            return NotFound();

        var principal = User.Identity?.IsAuthenticated == true
            ? User
            : tokenService.ValidateAccessToken(Request.Query["access_token"].ToString());
        var userId = principal?.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? principal?.FindFirstValue("sub");
        if (string.IsNullOrWhiteSpace(userId))
            return Unauthorized();

        var isActive = await dbContext.Users
            .AsNoTracking()
            .AnyAsync(user => user.Id == userId && user.IsActive, cancellationToken);
        if (!isActive)
            return Unauthorized();

        var relativeUrl = $"{UploadUrlPolicy.LocalPrefix}{candidateId}/{fileName}";
        var isAdmin = await dbContext.UserRoles
            .AsNoTracking()
            .AnyAsync(userRole => userRole.UserId == userId
                && dbContext.Roles.Any(role => role.Id == userRole.RoleId && role.Name == AppRoles.Admin),
                cancellationToken);
        var isOwner = await dbContext.Candidates
            .AsNoTracking()
            .AnyAsync(candidate => candidate.Id == candidateId && candidate.UserId == userId, cancellationToken);
        var isEmployer = await dbContext.Employers
            .AsNoTracking()
            .AnyAsync(employer => employer.UserId == userId
                && employer.MembershipStatus == MembershipStatus.Active
                && employer.IsActive
                && dbContext.Applications.Any(application => application.CandidateId == candidateId
                    && application.JobPosting.CompanyProfileId == employer.CompanyProfileId
                    && (application.SnapshotFileUrl == relativeUrl
                        || application.Resume.FileUrl == relativeUrl)),
                cancellationToken);

        if (!isAdmin && !isOwner && !isEmployer)
            return StatusCode(StatusCodes.Status403Forbidden);

        if (!fileStorage.TryResolvePath(relativeUrl, out var fullPath) || !System.IO.File.Exists(fullPath))
            return NotFound();

        Response.Headers["X-Content-Type-Options"] = "nosniff";
        return PhysicalFile(fullPath, contentType);
    }
}
