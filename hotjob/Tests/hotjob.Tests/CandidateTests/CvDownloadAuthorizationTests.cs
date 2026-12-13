using System.Security.Claims;
using hotjob.Controllers;
using hotjob.Data;
using hotjob.Models.Application;
using hotjob.Models.Job;
using hotjob.Models.Resume;
using hotjob.Models.Users;
using hotjob.Services.Candidate;
using hotjob.Tests.Support;
using hotjob.Tests.Support.ResumeParsing;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

namespace hotjob.Tests.CandidateTests;

public sealed class CvDownloadAuthorizationTests
{
    [Fact]
    public async Task Download_AnonymousAndUnrelatedCandidate_Rejected_OwnerEmployerAdminAllowed()
    {
        await using var fx = await TestFixture.CreateAsync();
        var root = Path.Combine(Path.GetTempPath(), "hotjob-cv-download-" + Guid.NewGuid().ToString("N"));
        try
        {
            var storage = new CvFileStorage(root, NullLogger<CvFileStorage>.Instance);

            var ownerUser = await fx.SeedUserAsync("owner-cv@example.test", "Str0ng!Pass", AppRoles.Candidate);
            var candidate = new Candidate { UserId = ownerUser.Id, FullName = "Owner" };
            fx.Db.Candidates.Add(candidate);
            await fx.Db.SaveChangesAsync();

            var otherUser = await fx.SeedUserAsync("other-cv@example.test", "Str0ng!Pass", AppRoles.Candidate);
            fx.Db.Candidates.Add(new Candidate { UserId = otherUser.Id, FullName = "Other" });
            await fx.Db.SaveChangesAsync();

            var employerUser = await fx.SeedUserAsync("emp-cv@example.test", "Str0ng!Pass", AppRoles.Employer);
            var adminUser = await fx.SeedUserAsync("admin-cv@example.test", "Str0ng!Pass", AppRoles.Admin);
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

            var controller = new CvDownloadController(fx.Db, storage, fx.TokenService);

            Assert.IsType<UnauthorizedResult>(await CallAsync(controller, null, AppRoles.Candidate, candidate.Id, fileName));
            Assert.IsType<PhysicalFileResult>(await CallAsync(controller, ownerUser, AppRoles.Candidate, candidate.Id, fileName));
            Assert.IsType<PhysicalFileResult>(await CallAsync(controller, employerUser, AppRoles.Employer, candidate.Id, fileName));
            Assert.IsType<PhysicalFileResult>(await CallAsync(controller, adminUser, AppRoles.Admin, candidate.Id, fileName));

            var forbidden = await CallAsync(controller, otherUser, AppRoles.Candidate, candidate.Id, fileName);
            Assert.Equal(StatusCodes.Status403Forbidden, ((StatusCodeResult)forbidden).StatusCode);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static async Task<IActionResult> CallAsync(
        CvDownloadController controller, ApplicationUser? user, string role, int candidateId, string fileName)
    {
        var identity = user is null
            ? new ClaimsIdentity()
            : new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, user.Id), new Claim(ClaimTypes.Role, role)],
                "TestJwt");
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) }
        };
        return await controller.Download(candidateId, fileName, default);
    }
}