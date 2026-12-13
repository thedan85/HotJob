using System.Security.Claims;
using System.Text.Json;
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
/// Serves stored CV files only to the owning candidate, an employer whose
/// application froze this exact file, or an administrator. Browser links carry
/// a short-lived single-file ticket (see <see cref="CvDownloadTicketService"/>);
/// API clients may use their Bearer token. Both paths re-check the account's
/// current session stamp, so ended sessions stop working immediately.
/// </summary>
[ApiController]
[AllowAnonymous]
public sealed class CvDownloadController(
    ApplicationDbContext dbContext,
    ICvFileStorage fileStorage,
    CvDownloadTicketService tickets) : ControllerBase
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

        var relativeUrl = $"{UploadUrlPolicy.LocalPrefix}{candidateId}/{fileName}";

        string? userId;
        string? stampFingerprint;
        var ticket = Request.Query["ticket"].ToString();
        if (!string.IsNullOrWhiteSpace(ticket))
        {
            if (!tickets.TryValidate(ticket, candidateId, relativeUrl, out userId, out stampFingerprint))
                return Unauthorized();
        }
        else if (User.Identity?.IsAuthenticated == true)
        {
            userId = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub");
            stampFingerprint = User.FindFirstValue(SessionStamp.ClaimType);
            if (string.IsNullOrWhiteSpace(userId))
                return Unauthorized();
        }
        else
        {
            return Unauthorized();
        }

        var account = await dbContext.Users
            .AsNoTracking()
            .Where(user => user.Id == userId)
            .Select(user => new { user.IsActive, user.SecurityStamp })
            .FirstOrDefaultAsync(cancellationToken);
        if (account is not { IsActive: true }
            || !SessionStamp.Matches(stampFingerprint, account.SecurityStamp))
        {
            return Unauthorized();
        }

        var isAdmin = await dbContext.UserRoles
            .AsNoTracking()
            .AnyAsync(userRole => userRole.UserId == userId
                && dbContext.Roles.Any(role => role.Id == userRole.RoleId && role.Name == AppRoles.Admin),
                cancellationToken);
        var isOwner = await dbContext.Candidates
            .AsNoTracking()
            .AnyAsync(candidate => candidate.Id == candidateId && candidate.UserId == userId, cancellationToken);

        var isEmployer = false;
        if (!isAdmin && !isOwner)
        {
            var companyIds = await dbContext.Employers
                .AsNoTracking()
                .Where(employer => employer.UserId == userId
                    && employer.MembershipStatus == MembershipStatus.Active
                    && employer.IsActive
                    && dbContext.Users.Any(user => user.Id == employer.UserId && user.IsActive))
                .Select(employer => employer.CompanyProfileId)
                .ToListAsync(cancellationToken);
            if (companyIds.Count > 0)
            {
                // Intentional retention: withdrawn/rejected applications keep
                // access to their frozen snapshot file. The application row is
                // the employer's record of what was submitted; retracting access
                // on a status change is a product decision. Do not add a status
                // filter here without that decision.
                var snapshots = await dbContext.Applications
                    .AsNoTracking()
                    .Where(application => application.CandidateId == candidateId
                        && companyIds.Contains(application.JobPosting.CompanyProfileId))
                    .Select(application => new { application.SnapshotFileUrl, application.SnapshotJson })
                    .ToListAsync(cancellationToken);
                isEmployer = snapshots.Any(snapshot =>
                    string.Equals(snapshot.SnapshotFileUrl, relativeUrl, StringComparison.Ordinal)
                    || SnapshotJsonReferencesFile(snapshot.SnapshotJson, relativeUrl));
            }
        }

        if (!isAdmin && !isOwner && !isEmployer)
            return StatusCode(StatusCodes.Status403Forbidden);

        if (!fileStorage.TryResolvePath(relativeUrl, out var fullPath) || !System.IO.File.Exists(fullPath))
            return NotFound();

        Response.Headers["X-Content-Type-Options"] = "nosniff";
        Response.Headers.CacheControl = "private, no-store";
        Response.Headers.Pragma = "no-cache";
        return PhysicalFile(fullPath, contentType);
    }

    private static bool SnapshotJsonReferencesFile(string? snapshotJson, string relativeUrl)
    {
        if (string.IsNullOrWhiteSpace(snapshotJson))
            return false;
        try
        {
            using var document = JsonDocument.Parse(snapshotJson);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.EnumerateObject().Any(property =>
                    string.Equals(property.Name, "FileUrl", StringComparison.OrdinalIgnoreCase)
                    && property.Value.ValueKind == JsonValueKind.String
                    && string.Equals(property.Value.GetString(), relativeUrl, StringComparison.Ordinal));
        }
        catch (JsonException)
        {
            return false;
        }
    }
}