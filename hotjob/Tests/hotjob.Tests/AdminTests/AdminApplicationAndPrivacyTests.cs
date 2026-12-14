using System.Text.Json;
using hotjob.Data;
using hotjob.DTOs.Admin;
using hotjob.Models;
using hotjob.Models.Admin;
using hotjob.Models.Application;
using hotjob.Models.Billing;
using hotjob.Models.Job;
using hotjob.Models.Resume;
using hotjob.Models.Users;
using hotjob.Services.Admin;
using hotjob.Services.Candidate;
using hotjob.Services.Common;
using hotjob.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace hotjob.Tests.AdminTests;

/// <summary>Admin phase 4: application dispute view and candidate data erasure.</summary>
public sealed class AdminApplicationAndPrivacyTests
{
    private const string AdminEmail = "moderator@example.com";

    private sealed class RecordingCvStorage : ICvFileStorage
    {
        public List<string> Deleted { get; } = [];

        public Task<ServiceResult<string>> SaveAsync(int candidateId, string? fileName, long length, Stream content, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<bool> DeleteAsync(string? relativeUrl, CancellationToken cancellationToken = default)
        {
            if (relativeUrl is not null)
                Deleted.Add(relativeUrl);
            return Task.FromResult(true);
        }

        public bool TryResolvePath(string? relativeUrl, out string fullPath) { fullPath = string.Empty; return false; }
    }

    private static async Task<string> SignInAdminAsync(TestFixture fx)
    {
        var admin = await fx.SeedUserAsync(AdminEmail, role: AppRoles.Admin);
        fx.SignInAdminOnCircuit(admin.Id, AdminEmail);
        return admin.Id;
    }

    private static AdminPrivacyService PrivacyService(TestFixture fx, RecordingCvStorage storage) =>
        new(fx.Db, fx.CreateAuditService(), storage, NullLogger<AdminPrivacyService>.Instance);

    private sealed record Seed(
        Candidate Candidate,
        string CandidateEmail,
        Resume AppliedResume,
        Resume SpareResume,
        Application Application,
        JobPosting Job,
        CompanyProfile Company,
        Employer Owner);

    private static async Task<Seed> SeedAsync(TestFixture fx)
    {
        var company = await MatchTestData.CreateCompanyAsync(fx);
        company.CompanyName = "Acme";
        var owner = await MatchTestData.CreateEmployerAsync(fx, company.Id, "hr@acme.test");
        var job = await MatchTestData.CreateJobAsync(fx, company.Id, [], title: "Backend dev");
        var other = await MatchTestData.CreateJobAsync(fx, company.Id, [], title: "Frontend dev");

        var (candidate, resume) = await MatchTestData.CreateCandidateAsync(fx, "alice@example.com", ("C#", 3));
        candidate.FullName = "Alice Nguyen";
        candidate.Address = "12 Le Loi";
        candidate.Summary = "Backend engineer";
        candidate.IsDiscoverable = true;
        resume.FileUrl = "/uploads/cv/1/alice.pdf";
        resume.Summary = "My CV";
        fx.Db.Educations.Add(new Education { ResumeId = resume.Id, SchoolName = "HCMUT" });
        fx.Db.WorkExperiences.Add(new WorkExperience { ResumeId = resume.Id, CompanyName = "Old Co", JobTitle = "Dev" });
        var spare = new Resume { CandidateId = candidate.Id, Title = "Spare", FileUrl = "/uploads/cv/1/spare.pdf" };
        fx.Db.Resumes.Add(spare);
        await fx.Db.SaveChangesAsync();

        var application = await MatchTestData.CreateApplicationAsync(fx, job, resume, candidate, ApplicationStatus.Interviewing);
        application.AppliedAt = DateTime.UtcNow.AddDays(-5);
        application.CoverLetter = "Please hire me";
        application.SnapshotFileUrl = "/uploads/cv/1/alice-snapshot.pdf";
        application.SnapshotSummary = "My CV";
        application.SnapshotJson = JsonSerializer.Serialize(new ResumeSnapshot(
            "Primary CV", "My CV", "/uploads/cv/1/alice-snapshot.pdf",
            [new SnapshotEducation("HCMUT", "CS", null, null, 3.5, null)],
            [new SnapshotWorkExperience("Old Co", "Dev", null, null, null)],
            [new SnapshotSkill(1, "C#", 3)]));
        fx.Db.ApplicationStatusHistories.Add(new ApplicationStatusHistory
        {
            ApplicationId = application.Id, Status = ApplicationStatus.Interviewing, ChangedByUserId = owner.UserId,
            Notes = "Strong profile", ChangedAt = DateTime.UtcNow.AddDays(-3)
        });
        fx.Db.Interviews.Add(new Interview { ApplicationId = application.Id, InterviewDate = DateTime.UtcNow.AddDays(2), LocationOrLink = "Zoom" });
        fx.Db.Notifications.AddRange(
            new Notification { UserId = candidate.UserId, Title = "Application Interviewing", Content = "Your application for \"Backend dev\" is now Interviewing.", CreatedAt = DateTime.UtcNow.AddDays(-3) },
            new Notification { UserId = candidate.UserId, Title = "Application closed", Content = "Closed.", RelatedJobPostingId = job.Id, CreatedAt = DateTime.UtcNow.AddDays(-1) },
            new Notification { UserId = candidate.UserId, Title = "Other job", Content = "Your application for \"Frontend dev\" is now Viewed.", CreatedAt = DateTime.UtcNow.AddDays(-2) },
            new Notification { UserId = candidate.UserId, Title = "Too early", Content = "About \"Backend dev\".", CreatedAt = DateTime.UtcNow.AddDays(-10) });
        fx.Db.SavedJobs.Add(new SavedJob { CandidateId = candidate.Id, JobPostingId = other.Id });
        fx.Db.Reviews.Add(new Review { CompanyProfileId = company.Id, CandidateId = candidate.Id, RatingScore = 4, ReviewText = "Nice team" });
        fx.Db.RefreshTokens.Add(new RefreshToken { TokenHash = "hash-1", UserId = candidate.UserId, ExpiresAtUtc = DateTime.UtcNow.AddDays(7) });
        await fx.Db.SaveChangesAsync();
        fx.Db.ChangeTracker.Clear();
        return new Seed(candidate, "alice@example.com", resume, spare, application, job, company, owner);
    }

    // ------------------------------------------------------------------ dispute view

    [Fact]
    public async Task ApplicationList_FiltersBySearchStatusJobAndCompany()
    {
        await using var fx = await TestFixture.CreateAsync();
        var seed = await SeedAsync(fx);
        var service = new AdminApplicationService(fx.Db);

        async Task<int> CountAsync(AdminApplicationQuery query) => (await service.ListAsync(query)).Data!.TotalCount;

        Assert.Equal(1, await CountAsync(new AdminApplicationQuery { Search = "ALICE@" }));
        Assert.Equal(1, await CountAsync(new AdminApplicationQuery { Search = "backend" }));
        Assert.Equal(1, await CountAsync(new AdminApplicationQuery { Search = "acme" }));
        Assert.Equal(0, await CountAsync(new AdminApplicationQuery { Search = "nobody" }));
        Assert.Equal(1, await CountAsync(new AdminApplicationQuery { Status = ApplicationStatus.Interviewing }));
        Assert.Equal(0, await CountAsync(new AdminApplicationQuery { Status = ApplicationStatus.Rejected }));
        Assert.Equal(1, await CountAsync(new AdminApplicationQuery { JobId = seed.Job.Id, CompanyId = seed.Company.Id }));

        var row = Assert.Single((await service.ListAsync(new AdminApplicationQuery())).Data!.Items);
        Assert.Equal(("Alice Nguyen", "alice@example.com", "Backend dev", "Acme"), (row.CandidateName, row.CandidateEmail, row.JobTitle, row.CompanyName));
    }

    [Fact]
    public async Task ApplicationDetail_ShowsSnapshotHistoryInterviewsAndRelatedMessages()
    {
        await using var fx = await TestFixture.CreateAsync();
        var seed = await SeedAsync(fx);

        var result = await new AdminApplicationService(fx.Db).GetDetailAsync(seed.Application.Id);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        var detail = result.Data!;
        Assert.Equal("Please hire me", detail.CoverLetter);
        Assert.False(detail.CandidateAnonymized);
        Assert.Equal("Primary CV", detail.Snapshot!.Title);
        Assert.Equal("HCMUT", Assert.Single(detail.Snapshot.Educations).SchoolName);
        var history = Assert.Single(detail.History);
        Assert.Equal(("hr@acme.test", "Strong profile"), (history.ChangedByEmail, history.Notes));
        Assert.Equal("Zoom", Assert.Single(detail.Interviews).LocationOrLink);
        Assert.Equal(["Application Interviewing", "Application closed"], detail.Messages.Select(m => m.Title).ToArray());

        Assert.Equal(ServiceErrorType.NotFound, (await new AdminApplicationService(fx.Db).GetDetailAsync(9999)).ErrorType);
    }

    [Fact]
    public async Task ApplicationDetail_SuccessWritesOneAuditRow_FailureWritesNone()
    {
        await using var fx = await TestFixture.CreateAsync();
        var seed = await SeedAsync(fx);
        await SignInAdminAsync(fx);
        var service = new AdminApplicationService(fx.Db, fx.CreateAuditService());

        var result = await service.GetDetailAsync(seed.Application.Id);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        var logs = await fx.Db.AdminAuditLogs.AsNoTracking()
            .Where(log => log.Action == AuditActions.ApplicationView)
            .ToListAsync();
        var log = Assert.Single(logs);
        Assert.Equal(AuditTargetTypes.Application, log.TargetType);
        Assert.Equal(seed.Application.Id.ToString(), log.TargetId);
        Assert.Contains(seed.Job.Title, log.Detail);
        Assert.Contains(seed.Company.CompanyName, log.Detail);

        var failed = await service.GetDetailAsync(9999);

        Assert.Equal(ServiceErrorType.NotFound, failed.ErrorType);
        Assert.Equal(1, await fx.Db.AdminAuditLogs.AsNoTracking()
            .CountAsync(log => log.Action == AuditActions.ApplicationView));
    }

    [Fact]
    public async Task ApplicationDetail_AuditFailure_DoesNotFailRead()
    {
        await using var fx = await TestFixture.CreateAsync();
        var seed = await SeedAsync(fx);
        // No admin is signed in, so the real audit service cannot attribute the read and throws.
        var service = new AdminApplicationService(fx.Db, fx.CreateAuditService());

        var result = await service.GetDetailAsync(seed.Application.Id);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal(seed.Application.Id, result.Data!.Id);
        Assert.Empty(await fx.Db.AdminAuditLogs.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task ApplicationDetail_AuditSaveFailure_DetachesPendingAuditRow()
    {
        await using var fx = await TestFixture.CreateAsync();
        var seed = await SeedAsync(fx);
        var service = new AdminApplicationService(fx.Db, new FailingAuditService(fx.Db));

        var result = await service.GetDetailAsync(seed.Application.Id);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.DoesNotContain(fx.Db.ChangeTracker.Entries<AdminAuditLog>(), entry => entry.State == EntityState.Added);
    }

    private sealed class FailingAuditService(ApplicationDbContext db) : IAdminAuditService
    {
        public Task<string> GetRequiredAdminIdAsync() => Task.FromResult("admin-1");

        public Task LogAsync(string action, string targetType, string targetId, string? detail = null)
        {
            db.AdminAuditLogs.Add(new AdminAuditLog
            {
                AdminUserId = "admin-1",
                AdminEmail = "admin@example.com",
                Action = action,
                TargetType = targetType,
                TargetId = targetId,
                Detail = detail
            });
            throw new InvalidOperationException("Audit storage is unavailable.");
        }

        public Task<ServiceResult<hotjob.DTOs.Job.PagedResponse<AdminAuditLogDto>>> GetLogsAsync(
            int page,
            int pageSize,
            string? action = null,
            string? targetType = null,
            string? adminEmail = null,
            DateTime? from = null,
            DateTime? to = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    // ------------------------------------------------------------------ erasure

    [Fact]
    public async Task Anonymize_ErasesPersonalData_KeepsSharedRecords()
    {
        await using var fx = await TestFixture.CreateAsync();
        var adminId = await SignInAdminAsync(fx);
        var seed = await SeedAsync(fx);
        await fx.CreateAdminService().SetUserActiveAsync(seed.Candidate.UserId, active: false); // audit entry quoting the email
        await fx.CreateAdminService().SetUserActiveAsync(seed.Candidate.UserId, active: true);
        fx.Db.ChangeTracker.Clear();
        var storage = new RecordingCvStorage();

        var result = await PrivacyService(fx, storage).AnonymizeCandidateAsync(seed.Candidate.UserId, "Ticket #42", " Alice@Example.com ");

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal(new AdminAnonymizeResultDto(1, 1, 1, 3, ApplicationsWithdrawn: 1, InterviewsCancelled: 1), result.Data);
        fx.Db.ChangeTracker.Clear();

        var user = await fx.Db.Users.AsNoTracking().SingleAsync(u => u.Id == seed.Candidate.UserId);
        Assert.True(AdminPrivacyService.IsAnonymizedEmail(user.Email));
        Assert.Equal(user.Email, user.UserName);
        Assert.False(user.IsActive);
        Assert.Null(user.PasswordHash);

        var candidate = await fx.Db.Candidates.AsNoTracking().SingleAsync(c => c.Id == seed.Candidate.Id);
        Assert.Equal((AdminPrivacyService.AnonymizedName, null, null, false), (candidate.FullName, candidate.Address, candidate.Summary, candidate.IsDiscoverable));

        var resumes = await fx.Db.Resumes.AsNoTracking().Where(r => r.CandidateId == seed.Candidate.Id).ToListAsync();
        var kept = Assert.Single(resumes); // the spare resume had no application and is gone
        Assert.Equal((seed.AppliedResume.Id, AdminPrivacyService.RemovedResumeTitle, null, null), (kept.Id, kept.Title, kept.FileUrl, kept.Summary));
        Assert.False(await fx.Db.Educations.AnyAsync());
        Assert.False(await fx.Db.WorkExperiences.AnyAsync());
        Assert.False(await fx.Db.ResumeSkills.AnyAsync());

        // The application stays for the employer's records but is withdrawn, and its interview cancelled.
        var application = await fx.Db.Applications.AsNoTracking().SingleAsync();
        Assert.Equal((ApplicationStatus.Withdrawn, null, null, null), (application.CurrentStatus, application.CoverLetter, application.SnapshotJson, application.SnapshotFileUrl));
        var latest = await fx.Db.ApplicationStatusHistories.AsNoTracking()
            .Where(h => h.ApplicationId == application.Id)
            .OrderByDescending(h => h.Id)
            .FirstAsync();
        Assert.Equal((ApplicationStatus.Withdrawn, ApplicationHistoryNotes.CandidateDataErased, adminId), (latest.Status, latest.Notes, latest.ChangedByUserId));
        Assert.Equal(2, await fx.Db.ApplicationStatusHistories.CountAsync(h => h.ApplicationId == application.Id));
        var erasedInterview = await fx.Db.Interviews.AsNoTracking().SingleAsync();
        Assert.Equal(InterviewStatus.Cancelled, erasedInterview.Status);
        Assert.Equal(1L, erasedInterview.Revision);

        Assert.False(await fx.Db.SavedJobs.AnyAsync());
        Assert.False(await fx.Db.Notifications.AnyAsync(n => n.UserId == seed.Candidate.UserId));
        // The affected employer gets a fresh withdrawal/erasure notice for the withdrawn
        // application, linked to its job and carrying none of the erased identity.
        var erasureNote = Assert.Single(await fx.Db.Notifications.AsNoTracking()
            .Where(n => n.UserId == seed.Owner.UserId).ToListAsync());
        Assert.Equal(NotificationKinds.ApplicationWithdrawn, erasureNote.Kind);
        Assert.Equal(seed.Job.Id, erasureNote.RelatedJobPostingId);
        Assert.Contains("Backend dev", erasureNote.Content);
        Assert.Contains("erased", erasureNote.Content, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Alice", erasureNote.Content, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull((await fx.Db.RefreshTokens.AsNoTracking().SingleAsync()).RevokedAtUtc);
        Assert.Equal(4, (await fx.Db.Reviews.AsNoTracking().SingleAsync()).RatingScore);

        Assert.Equal(
            ["/uploads/cv/1/alice-snapshot.pdf", "/uploads/cv/1/alice.pdf", "/uploads/cv/1/spare.pdf"],
            storage.Deleted.OrderBy(path => path).ToArray());

        var logs = await fx.Db.AdminAuditLogs.AsNoTracking().OrderBy(l => l.Id).ToListAsync();
        Assert.All(logs, log => Assert.DoesNotContain("alice@example.com", log.Detail ?? string.Empty, StringComparison.OrdinalIgnoreCase));
        Assert.Equal((AuditActions.UserAnonymize, seed.Candidate.UserId), (logs[^1].Action, logs[^1].TargetId));
        Assert.Contains("Ticket #42", logs[^1].Detail);

        var detail = (await new AdminApplicationService(fx.Db).GetDetailAsync(seed.Application.Id)).Data!;
        Assert.True(detail.CandidateAnonymized);
        Assert.Null(detail.Snapshot);
        Assert.Equal(AdminPrivacyService.AnonymizedName, detail.CandidateName);
        _ = adminId;
    }

    [Fact]
    public async Task Anonymize_OfferedApplication_KeepsOutcomeButNotifiesEmployerOfErasure()
    {
        await using var fx = await TestFixture.CreateAsync();
        await SignInAdminAsync(fx);
        var seed = await SeedAsync(fx);
        var application = await fx.Db.Applications.SingleAsync(a => a.Id == seed.Application.Id);
        application.CurrentStatus = ApplicationStatus.Offered;
        await fx.Db.SaveChangesAsync();
        fx.Db.ChangeTracker.Clear();
        var storage = new RecordingCvStorage();

        var result = await PrivacyService(fx, storage).AnonymizeCandidateAsync(seed.Candidate.UserId, "Ticket #43", seed.CandidateEmail);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal(0, result.Data!.ApplicationsWithdrawn);
        fx.Db.ChangeTracker.Clear();
        // Offered outcome is kept; the employer is still told the data behind it is erased.
        Assert.Equal(ApplicationStatus.Offered,
            (await fx.Db.Applications.AsNoTracking().SingleAsync()).CurrentStatus);
        var note = Assert.Single(await fx.Db.Notifications.AsNoTracking()
            .Where(n => n.UserId == seed.Owner.UserId).ToListAsync());
        Assert.Equal(NotificationKinds.ApplicationErased, note.Kind);
        Assert.Equal(seed.Job.Id, note.RelatedJobPostingId);
        Assert.Contains("Backend dev", note.Content);
        Assert.DoesNotContain("Alice", note.Content, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Anonymize_RefusesUnsafeOrUnconfirmedRequests()
    {
        await using var fx = await TestFixture.CreateAsync();
        var adminId = await SignInAdminAsync(fx);
        var seed = await SeedAsync(fx);
        var otherAdmin = await fx.SeedUserAsync("admin2@example.com", role: AppRoles.Admin);
        var employerOnly = seed.Owner.UserId;
        var storage = new RecordingCvStorage();
        var service = PrivacyService(fx, storage);

        Assert.Equal(ServiceErrorType.Validation, (await service.AnonymizeCandidateAsync(seed.Candidate.UserId, " ", seed.CandidateEmail)).ErrorType);
        Assert.Equal(ServiceErrorType.Validation, (await service.AnonymizeCandidateAsync(seed.Candidate.UserId, "x", "wrong@example.com")).ErrorType);
        Assert.Equal(ServiceErrorType.Conflict, (await service.AnonymizeCandidateAsync(adminId, "x", AdminEmail)).ErrorType);
        Assert.Equal(ServiceErrorType.Conflict, (await service.AnonymizeCandidateAsync(otherAdmin.Id, "x", "admin2@example.com")).ErrorType);
        Assert.Equal(ServiceErrorType.Conflict, (await service.AnonymizeCandidateAsync(employerOnly, "x", "hr@acme.test")).ErrorType);
        Assert.Equal(ServiceErrorType.NotFound, (await service.AnonymizeCandidateAsync("missing", "x", "x")).ErrorType);

        Assert.Empty(storage.Deleted);
        Assert.Empty(await fx.Db.AdminAuditLogs.ToListAsync());
        Assert.Equal("Alice Nguyen", (await fx.Db.Candidates.AsNoTracking().SingleAsync()).FullName);

        Assert.True((await service.AnonymizeCandidateAsync(seed.Candidate.UserId, "x", seed.CandidateEmail)).Success);
        fx.Db.ChangeTracker.Clear();
        var anonymizedEmail = (await fx.Db.Users.AsNoTracking().SingleAsync(u => u.Id == seed.Candidate.UserId)).Email!;
        Assert.Equal(ServiceErrorType.Conflict, (await service.AnonymizeCandidateAsync(seed.Candidate.UserId, "x", anonymizedEmail)).ErrorType);
    }

    [Fact]
    public async Task Anonymize_WithoutSignedInAdmin_Throws_AndChangesNothing()
    {
        await using var fx = await TestFixture.CreateAsync();
        var seed = await SeedAsync(fx);
        var storage = new RecordingCvStorage();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PrivacyService(fx, storage).AnonymizeCandidateAsync(seed.Candidate.UserId, "x", seed.CandidateEmail));

        Assert.Empty(storage.Deleted);
        Assert.Equal("Alice Nguyen", (await fx.Db.Candidates.AsNoTracking().SingleAsync()).FullName);
    }
}
