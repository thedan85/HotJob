using System.Security.Claims;
using hotjob.Controllers;
using hotjob.Data;
using hotjob.Models.Application;
using hotjob.Models.Job;
using hotjob.Models.Resume;
using hotjob.Models.Users;
using hotjob.Services.Authentication;
using hotjob.Services.Candidate;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using hotjob.Tests.Support;
using hotjob.Tests.Support.ResumeParsing;

namespace hotjob.Tests.CandidateTests;

public sealed class CvDownloadAuthorizationTests
{
    private static CvDownloadTicketService NewTickets(FakeTimeProvider clock) =>
        new(Options.Create(new JwtOptions
        {
            SecretKey = "test-secret-key-at-least-32-chars-long",
            Issuer = "HotJobTest",
            Audience = "HotJobTestClient"
        }), clock);

    [Fact]
    public async Task Download_AnonymousAndUnrelatedCandidate_Rejected_OwnerEmployerAdminAllowed()
    {
        await using var fx = await TestFixture.CreateAsync();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var root = Path.Combine(Path.GetTempPath(), "hotjob-cv-download-" + Guid.NewGuid().ToString("N"));
        try
        {
            var storage = new CvFileStorage(root, NullLogger<CvFileStorage>.Instance);
            var tickets = NewTickets(clock);

            var ownerUser = await fx.SeedUserAsync("owner-cv@example.test", "Str0ng!Pass1", AppRoles.Candidate);
            var candidate = new Candidate { UserId = ownerUser.Id, FullName = "Owner" };
            fx.Db.Candidates.Add(candidate);
            await fx.Db.SaveChangesAsync();

            var otherUser = await fx.SeedUserAsync("other-cv@example.test", "Str0ng!Pass1", AppRoles.Candidate);
            fx.Db.Candidates.Add(new Candidate { UserId = otherUser.Id, FullName = "Other" });
            await fx.Db.SaveChangesAsync();

            var employerUser = await fx.SeedUserAsync("emp-cv@example.test", "Str0ng!Pass1", AppRoles.Employer);
            var adminUser = await fx.SeedUserAsync("admin-cv@example.test", "Str0ng!Pass1", AppRoles.Admin);
            var company = new CompanyProfile { CompanyName = "Cv Co", Status = CompanyStatus.Approved };
            fx.Db.CompanyProfiles.Add(company);
            await fx.Db.SaveChangesAsync();
            fx.Db.Employers.Add(new Employer
            {
                UserId = employerUser.Id,
                CompanyProfileId = company.Id,
                FullName = "HR",
                MembershipStatus = MembershipStatus.Active
            });
            var job = new JobPosting
            {
                CompanyProfileId = company.Id,
                Title = "Dev",
                Description = "d",
                Status = JobStatus.Published
            };
            fx.Db.JobPostings.Add(job);
            await fx.Db.SaveChangesAsync();

            string url;
            await using (var content = new MemoryStream(ResumeDocumentFactory.Pdf("cv")))
            {
                var saved = await storage.SaveAsync(candidate.Id, "cv.pdf", content.Length, content);
                Assert.True(saved.Success, string.Join("; ", saved.Errors));
                url = saved.Data!;
            }
            var fileName = url[(url.LastIndexOf('/') + 1)..];

            var resume = new Resume { CandidateId = candidate.Id, Title = "CV", FileUrl = url };
            fx.Db.Resumes.Add(resume);
            await fx.Db.SaveChangesAsync();
            fx.Db.Applications.Add(new Application
            {
                CandidateId = candidate.Id,
                ResumeId = resume.Id,
                JobPostingId = job.Id,
                SnapshotFileUrl = url
            });
            await fx.Db.SaveChangesAsync();
            fx.Db.ChangeTracker.Clear();

            var controller = new CvDownloadController(fx.Db, storage, tickets);

            Assert.IsType<UnauthorizedResult>(await CallAsync(controller, null, AppRoles.Candidate, candidate.Id, fileName));
            Assert.IsType<PhysicalFileResult>(await CallAsync(controller, ownerUser, AppRoles.Candidate, candidate.Id, fileName));
            Assert.IsType<PhysicalFileResult>(await CallAsync(controller, employerUser, AppRoles.Employer, candidate.Id, fileName));
            Assert.IsType<PhysicalFileResult>(await CallAsync(controller, adminUser, AppRoles.Admin, candidate.Id, fileName));

            var forbidden = await CallAsync(controller, otherUser, AppRoles.Candidate, candidate.Id, fileName);
            Assert.Equal(StatusCodes.Status403Forbidden, ((StatusCodeResult)forbidden).StatusCode);

            // Cache headers keep the PII file out of shared/proxy caches.
            var ownerCall = await CallAsync(controller, ownerUser, AppRoles.Candidate, candidate.Id, fileName);
            Assert.IsType<PhysicalFileResult>(ownerCall);
            Assert.Equal("private, no-store", controller.Response.Headers.CacheControl.ToString());
            Assert.Equal("no-cache", controller.Response.Headers.Pragma.ToString());

            // Ticket path: the owner's ticket downloads; an expired or tampered one does not.
            var stamp = SessionStamp.Fingerprint(ownerUser.SecurityStamp);
            var ticket = tickets.Mint(ownerUser.Id, stamp, candidate.Id, url);
            Assert.IsType<PhysicalFileResult>(
                await CallAsync(controller, null, AppRoles.Candidate, candidate.Id, fileName, ticket));

            clock.Advance(TimeSpan.FromSeconds(61));
            Assert.IsType<UnauthorizedResult>(
                await CallAsync(controller, null, AppRoles.Candidate, candidate.Id, fileName, ticket));

            var fresh = tickets.Mint(ownerUser.Id, stamp, candidate.Id, url);
            var tampered = fresh[..^1] + (fresh[^1] == 'A' ? 'B' : 'A');
            Assert.IsType<UnauthorizedResult>(
                await CallAsync(controller, null, AppRoles.Candidate, candidate.Id, fileName, tampered));

            // Full API access tokens in the query string no longer work at all.
            var accessToken = fx.TokenService.CreateAccessToken(ownerUser, [AppRoles.Candidate], out _);
            Assert.IsType<UnauthorizedResult>(
                await CallAsync(controller, null, AppRoles.Candidate, candidate.Id, fileName, accessToken: accessToken));

            // Traversal file names never resolve.
            Assert.IsType<NotFoundResult>(
                await CallAsync(controller, ownerUser, AppRoles.Candidate, candidate.Id, "../secret.pdf"));
            Assert.IsType<NotFoundResult>(
                await CallAsync(controller, ownerUser, AppRoles.Candidate, candidate.Id, "..\\secret.pdf"));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Download_TicketFromEndedSession_IsRejected()
    {
        await using var fx = await TestFixture.CreateAsync();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var root = Path.Combine(Path.GetTempPath(), "hotjob-cv-ticket-" + Guid.NewGuid().ToString("N"));
        try
        {
            var storage = new CvFileStorage(root, NullLogger<CvFileStorage>.Instance);
            var tickets = NewTickets(clock);
            var ownerUser = await fx.SeedUserAsync("owner-ticket@example.test", "Str0ng!Pass1", AppRoles.Candidate);
            var candidate = new Candidate { UserId = ownerUser.Id, FullName = "Owner" };
            fx.Db.Candidates.Add(candidate);
            await fx.Db.SaveChangesAsync();

            string url;
            await using (var content = new MemoryStream(ResumeDocumentFactory.Pdf("cv")))
            {
                var saved = await storage.SaveAsync(candidate.Id, "cv.pdf", content.Length, content);
                Assert.True(saved.Success, string.Join("; ", saved.Errors));
                url = saved.Data!;
            }
            var fileName = url[(url.LastIndexOf('/') + 1)..];
            fx.Db.ChangeTracker.Clear();

            var ticket = tickets.Mint(ownerUser.Id, SessionStamp.Fingerprint(ownerUser.SecurityStamp), candidate.Id, url);
            var controller = new CvDownloadController(fx.Db, storage, tickets);
            Assert.IsType<PhysicalFileResult>(
                await CallAsync(controller, null, AppRoles.Candidate, candidate.Id, fileName, ticket));

            var trackedUser = await fx.UserManager.FindByIdAsync(ownerUser.Id);
            trackedUser!.SecurityStamp = Guid.NewGuid().ToString("N");
            await fx.UserManager.UpdateAsync(trackedUser);

            Assert.IsType<UnauthorizedResult>(
                await CallAsync(controller, null, AppRoles.Candidate, candidate.Id, fileName, ticket));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Download_Employer_LiveResumeFileRejected_SnapshotFileAllowed()
    {
        await using var fx = await TestFixture.CreateAsync();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var root = Path.Combine(Path.GetTempPath(), "hotjob-cv-employer-" + Guid.NewGuid().ToString("N"));
        try
        {
            var storage = new CvFileStorage(root, NullLogger<CvFileStorage>.Instance);
            var tickets = NewTickets(clock);

            var candidateUser = await fx.SeedUserAsync("cand-emp@example.test", "Str0ng!Pass1", AppRoles.Candidate);
            var candidate = new Candidate { UserId = candidateUser.Id, FullName = "Cand" };
            fx.Db.Candidates.Add(candidate);
            await fx.Db.SaveChangesAsync();
            var employerUser = await fx.SeedUserAsync("emp-live@example.test", "Str0ng!Pass1", AppRoles.Employer);
            var company = new CompanyProfile { CompanyName = "Live Co", Status = CompanyStatus.Approved };
            fx.Db.CompanyProfiles.Add(company);
            await fx.Db.SaveChangesAsync();
            fx.Db.Employers.Add(new Employer
            {
                UserId = employerUser.Id,
                CompanyProfileId = company.Id,
                FullName = "HR",
                MembershipStatus = MembershipStatus.Active
            });
            var job = new JobPosting
            {
                CompanyProfileId = company.Id,
                Title = "Dev",
                Description = "d",
                Status = JobStatus.Published
            };
            fx.Db.JobPostings.Add(job);
            await fx.Db.SaveChangesAsync();

            async Task<string> SaveOneAsync()
            {
                await using var content = new MemoryStream(ResumeDocumentFactory.Pdf("cv"));
                var saved = await storage.SaveAsync(candidate.Id, "cv.pdf", content.Length, content);
                Assert.True(saved.Success, string.Join("; ", saved.Errors));
                return saved.Data!;
            }

            var snapshotUrl = await SaveOneAsync();
            var liveUrl = await SaveOneAsync();
            var resume = new Resume { CandidateId = candidate.Id, Title = "CV", FileUrl = liveUrl };
            fx.Db.Resumes.Add(resume);
            await fx.Db.SaveChangesAsync();
            fx.Db.Applications.Add(new Application
            {
                CandidateId = candidate.Id,
                ResumeId = resume.Id,
                JobPostingId = job.Id,
                SnapshotFileUrl = snapshotUrl
            });
            await fx.Db.SaveChangesAsync();
            fx.Db.ChangeTracker.Clear();

            var controller = new CvDownloadController(fx.Db, storage, tickets);
            var liveName = liveUrl[(liveUrl.LastIndexOf('/') + 1)..];
            var snapshotName = snapshotUrl[(snapshotUrl.LastIndexOf('/') + 1)..];

            var live = await CallAsync(controller, employerUser, AppRoles.Employer, candidate.Id, liveName);
            Assert.Equal(StatusCodes.Status403Forbidden, ((StatusCodeResult)live).StatusCode);

            Assert.IsType<PhysicalFileResult>(
                await CallAsync(controller, employerUser, AppRoles.Employer, candidate.Id, snapshotName));

            // The owner can still fetch the live file.
            Assert.IsType<PhysicalFileResult>(
                await CallAsync(controller, candidateUser, AppRoles.Candidate, candidate.Id, liveName));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static async Task<IActionResult> CallAsync(
        CvDownloadController controller,
        ApplicationUser? user,
        string role,
        int candidateId,
        string fileName,
        string? ticket = null,
        string? accessToken = null)
    {
        var identity = user is null
            ? new ClaimsIdentity()
            : new ClaimsIdentity(
                [
                    new Claim(ClaimTypes.NameIdentifier, user.Id),
                    new Claim(ClaimTypes.Role, role),
                    new Claim(SessionStamp.ClaimType, SessionStamp.Fingerprint(user.SecurityStamp))
                ],
                "TestJwt");
        var httpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) };
        if (ticket is not null)
            httpContext.Request.QueryString = new QueryString("?ticket=" + Uri.EscapeDataString(ticket));
        else if (accessToken is not null)
            httpContext.Request.QueryString = new QueryString("?access_token=" + Uri.EscapeDataString(accessToken));
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
        return await controller.Download(candidateId, fileName, default);
    }
}