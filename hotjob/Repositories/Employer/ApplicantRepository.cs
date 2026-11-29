using hotjob.Data;
using hotjob.Models;
using hotjob.Models.Application;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace hotjob.Repositories.Employer;

/// <summary>EF Core implementation; ownership always scoped via Application.JobPosting.CompanyProfileId.</summary>
public sealed class ApplicantRepository(ApplicationDbContext db) : IApplicantRepository
{
    public Task<Models.Users.Employer?> GetEmployerByUserIdAsync(string userId, CancellationToken cancellationToken = default) =>
        db.Employers.AsNoTracking().Include(e => e.Company).FirstOrDefaultAsync(e => e.UserId == userId, cancellationToken);

    public async Task<(IReadOnlyList<Application> Items, int TotalCount)> ListOwnedAsync(
        int companyProfileId,
        int? jobPostingId,
        ApplicationStatus? status,
        string? search,
        int page,
        int pageSize,
        string? sort = null,
        double? minMatch = null,
        CancellationToken cancellationToken = default)
    {
        page = Math.Max(page, 1);
        pageSize = Math.Clamp(pageSize, 1, 100);
        var bestMatch = string.Equals(sort, "match", StringComparison.OrdinalIgnoreCase);

        var query = db.Applications
            .AsNoTracking()
            .Include(a => a.JobPosting)
            .Include(a => a.Candidate).ThenInclude(c => c.User)
            .Include(a => a.Resume)
            .Where(a => a.JobPosting.CompanyProfileId == companyProfileId);

        if (jobPostingId.HasValue)
            query = query.Where(a => a.JobPostingId == jobPostingId.Value);
        if (status.HasValue)
            query = query.Where(a => a.CurrentStatus == status.Value);
        if (minMatch is > 0)
        {
            query = query.Where(a => db.MatchScores.Any(score =>
                score.JobPostingId == a.JobPostingId
                && score.ResumeId == a.ResumeId
                && score.MatchPercentage >= minMatch.Value));
        }
        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = $"%{search.Trim()}%";
            query = query.Where(a =>
                EF.Functions.Like(a.Candidate.FullName, term) ||
                (a.Candidate.User.Email != null && EF.Functions.Like(a.Candidate.User.Email, term)));
        }

        var total = await query.CountAsync(cancellationToken);
        IQueryable<Application> ordered = query;

        if (bestMatch)
        {
            ordered =
                from application in query
                join score in db.MatchScores on
                    new { application.JobPostingId, application.ResumeId }
                    equals new { score.JobPostingId, score.ResumeId } into scores
                from score in scores.DefaultIfEmpty()
                orderby score == null ? -1d : score.MatchPercentage descending,
                    application.AppliedAt descending,
                    application.Id descending
                select application;
        }
        else
        {
            ordered = query
                .OrderByDescending(application => application.AppliedAt)
                .ThenByDescending(application => application.Id);
        }

        var items = await ordered
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);
        return (items, total);
    }

    public async Task<IReadOnlyDictionary<(int JobPostingId, int ResumeId), double>> ListMatchScoresAsync(
        IReadOnlyCollection<(int JobPostingId, int ResumeId)> keys,
        CancellationToken cancellationToken = default)
    {
        if (keys.Count == 0)
        {
            return new Dictionary<(int JobPostingId, int ResumeId), double>();
        }

        var jobIds = keys.Select(key => key.JobPostingId).Distinct().ToList();
        var resumeIds = keys.Select(key => key.ResumeId).Distinct().ToList();

        var rows = await db.MatchScores
            .AsNoTracking()
            .Where(score => jobIds.Contains(score.JobPostingId) && resumeIds.Contains(score.ResumeId))
            .Select(score => new { score.JobPostingId, score.ResumeId, score.MatchPercentage })
            .ToListAsync(cancellationToken);

        return rows
            .Where(row => keys.Contains((row.JobPostingId, row.ResumeId)))
            .ToDictionary(
                row => (row.JobPostingId, row.ResumeId),
                row => row.MatchPercentage);
    }

    public Task<Application?> GetOwnedDetailAsync(
        int companyProfileId,
        int applicationId,
        CancellationToken cancellationToken = default) =>
        db.Applications
            .AsNoTracking()
            .Include(a => a.JobPosting)
            .Include(a => a.Candidate).ThenInclude(c => c.User)
            .Include(a => a.Resume).ThenInclude(r => r.Educations)
            .Include(a => a.Resume).ThenInclude(r => r.WorkExperiences)
            .Include(a => a.Resume).ThenInclude(r => r.ResumeSkills).ThenInclude(rs => rs.Skill)
            .Include(a => a.StatusHistory).ThenInclude(h => h.ChangedBy)
            .Include(a => a.Interviews)
            .FirstOrDefaultAsync(
                a => a.Id == applicationId && a.JobPosting.CompanyProfileId == companyProfileId,
                cancellationToken);

    public Task<Application?> GetOwnedForUpdateAsync(
        int companyProfileId,
        int applicationId,
        CancellationToken cancellationToken = default) =>
        db.Applications
            .Include(a => a.JobPosting)
            .Include(a => a.Candidate)
            .FirstOrDefaultAsync(
                a => a.Id == applicationId && a.JobPosting.CompanyProfileId == companyProfileId,
                cancellationToken);

    public Task<bool> IsApplicationOwnedAsync(
        int companyProfileId,
        int applicationId,
        CancellationToken cancellationToken = default) =>
        db.Applications.AnyAsync(
            a => a.Id == applicationId && a.JobPosting.CompanyProfileId == companyProfileId,
            cancellationToken);

    public Task<bool> IsUserActiveAsync(string userId, CancellationToken cancellationToken = default) =>
        db.Users.AsNoTracking().AnyAsync(
            user => user.Id == userId && user.IsActive,
            cancellationToken);

    public async Task<int> TryUpdateApplicationStatusAsync(
        int companyProfileId,
        int applicationId,
        ApplicationStatus expectedStatus,
        ApplicationStatus targetStatus,
        CancellationToken cancellationToken = default)
    {
        var affected = await db.Applications
            .Where(application => application.Id == applicationId
                && application.JobPosting.CompanyProfileId == companyProfileId
                && application.CurrentStatus == expectedStatus)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(application => application.CurrentStatus, targetStatus),
                cancellationToken);

        // Detach on a lost CAS too: the next call on this scoped context must
        // read the winning status instead of replaying the stale expected value.
        var tracked = db.ChangeTracker.Entries<Application>()
            .FirstOrDefault(entry => entry.Entity.Id == applicationId);
        if (tracked is not null)
            tracked.State = EntityState.Detached;

        return affected;
    }

    public async Task<IReadOnlyList<Interview>> ListInterviewsAsync(
        int applicationId,
        CancellationToken cancellationToken = default) =>
        await db.Interviews
            .AsNoTracking()
            .Where(i => i.ApplicationId == applicationId)
            .OrderBy(i => i.InterviewDate)
            .ToListAsync(cancellationToken);

    public Task<Interview?> GetOwnedInterviewForUpdateAsync(
        int companyProfileId,
        int interviewId,
        CancellationToken cancellationToken = default) =>
        db.Interviews
            .Include(i => i.Application).ThenInclude(a => a.JobPosting)
            .Include(i => i.Application).ThenInclude(a => a.Candidate)
            .FirstOrDefaultAsync(
                i => i.Id == interviewId && i.Application.JobPosting.CompanyProfileId == companyProfileId,
                cancellationToken);

    public async Task<int> TryUpdateInterviewAsync(
        int companyProfileId,
        int interviewId,
        long expectedRevision,
        Interview replacement,
        CancellationToken cancellationToken = default)
    {
        var affected = await db.Interviews
            .Where(interview => interview.Id == interviewId
                && interview.Application.JobPosting.CompanyProfileId == companyProfileId
                && interview.Revision == expectedRevision)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(interview => interview.Round, replacement.Round)
                .SetProperty(interview => interview.InterviewDate, replacement.InterviewDate)
                .SetProperty(interview => interview.LocationOrLink, replacement.LocationOrLink)
                .SetProperty(interview => interview.InterviewType, replacement.InterviewType)
                .SetProperty(interview => interview.Notes, replacement.Notes)
                .SetProperty(interview => interview.Status, replacement.Status)
                .SetProperty(interview => interview.Revision, expectedRevision + 1),
                cancellationToken);

        // Detach on a lost CAS too: the next call on this scoped context must
        // read the winning revision instead of replaying the stale tracked row.
        var tracked = db.ChangeTracker.Entries<Interview>()
            .FirstOrDefault(entry => entry.Entity.Id == interviewId);
        if (tracked is not null)
            tracked.State = EntityState.Detached;

        return affected;
    }

    public void AddHistory(ApplicationStatusHistory history) => db.ApplicationStatusHistories.Add(history);

    public void AddNotification(Notification notification) => db.Notifications.Add(notification);

    public void DetachHistory(ApplicationStatusHistory history) =>
        db.Entry(history).State = EntityState.Detached;

    public void DetachNotification(Notification notification) =>
        db.Entry(notification).State = EntityState.Detached;

    public void AddInterview(Interview interview) => db.Interviews.Add(interview);

    public void DetachInterview(Interview interview) => db.Entry(interview).State = EntityState.Detached;

    public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default) =>
        db.SaveChangesAsync(cancellationToken);

    public Task<IDbContextTransaction> BeginTransactionAsync(CancellationToken cancellationToken = default) =>
        db.Database.BeginTransactionAsync(cancellationToken);
}
