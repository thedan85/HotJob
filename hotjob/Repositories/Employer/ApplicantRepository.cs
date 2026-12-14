using hotjob.Data;
using hotjob.Models;
using hotjob.Models.Application;
using hotjob.Services.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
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
            // Synthetic demo applications are dev seed data, never real applicants.
            .Where(a => a.JobPosting.CompanyProfileId == companyProfileId
                && !a.IsSynthetic
                && !(a.Candidate.User.Email != null && a.Candidate.User.Email.EndsWith("@example.invalid")));

        if (jobPostingId.HasValue)
            query = query.Where(a => a.JobPostingId == jobPostingId.Value);
        if (status.HasValue)
            query = query.Where(a => a.CurrentStatus == status.Value);
        // Match filtering/sorting below can only see persisted coverage rows.
        // ApplicantService.ListAsync therefore ensures a current row exists for
        // every matching applicant before calling this: without that step an
        // unscored applicant would be dropped here (filter) or coalesced to -1
        // (sort) regardless of real coverage. Applicants a job genuinely
        // cannot score (no required skills) keep no row: they cannot meet a
        // positive threshold and sink last in match order, with a null
        // percentage in the response — never an invented 0%.
        if (minMatch is > 0)
        {
            query = query.Where(a => db.MatchScores.Any(score =>
                score.JobPostingId == a.JobPostingId
                && score.ResumeId == a.ResumeId
                && score.AlgorithmUsed == Models.ML.MatchScore.CoverageAlgorithm
                && score.MatchPercentage >= minMatch.Value));
        }
        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = SqlLike.Contains(search);
            query = query.Where(a =>
                EF.Functions.Like(a.Candidate.FullName, term, SqlLike.EscapeCharacter) ||
                (a.Candidate.User.Email != null && EF.Functions.Like(a.Candidate.User.Email, term, SqlLike.EscapeCharacter)));
        }

        var total = await query.CountAsync(cancellationToken);
        var offset = (long)(page - 1) * pageSize;
        if (offset >= total)
        {
            return (Array.Empty<Application>(), total);
        }

        IQueryable<Application> ordered = query;

        if (bestMatch)
        {
            ordered =
                from application in query
                join score in db.MatchScores.Where(score =>
                        score.AlgorithmUsed == Models.ML.MatchScore.CoverageAlgorithm) on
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
            .Skip((int)offset)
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
            .Where(score => jobIds.Contains(score.JobPostingId)
                && resumeIds.Contains(score.ResumeId)
                && score.AlgorithmUsed == Models.ML.MatchScore.CoverageAlgorithm)
            .Select(score => new { score.JobPostingId, score.ResumeId, score.MatchPercentage })
            .ToListAsync(cancellationToken);

        return rows
            .Where(row => keys.Contains((row.JobPostingId, row.ResumeId)))
            .ToDictionary(
                row => (row.JobPostingId, row.ResumeId),
                row => row.MatchPercentage);
    }

    public async Task<IReadOnlyList<ApplicantMatchCandidate>> ListMatchScoringCandidatesAsync(
        int companyProfileId,
        int? jobPostingId,
        ApplicationStatus? status,
        string? search,
        CancellationToken cancellationToken = default)
    {
        var query = db.Applications
            .AsNoTracking()
            .Where(a => a.JobPosting.CompanyProfileId == companyProfileId
                && !a.IsSynthetic
                && !(a.Candidate.User.Email != null && a.Candidate.User.Email.EndsWith("@example.invalid")))
            // Only rows missing a current coverage score need scoring; loading every
            // application here made the pre-pass unbounded as applications grow.
            .Where(a => !db.MatchScores.Any(score =>
                score.JobPostingId == a.JobPostingId
                && score.ResumeId == a.ResumeId
                && score.AlgorithmUsed == Models.ML.MatchScore.CoverageAlgorithm));

        if (jobPostingId.HasValue)
            query = query.Where(a => a.JobPostingId == jobPostingId.Value);
        if (status.HasValue)
            query = query.Where(a => a.CurrentStatus == status.Value);
        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = SqlLike.Contains(search);
            query = query.Where(a =>
                EF.Functions.Like(a.Candidate.FullName, term, SqlLike.EscapeCharacter) ||
                (a.Candidate.User.Email != null && EF.Functions.Like(a.Candidate.User.Email, term, SqlLike.EscapeCharacter)));
        }

        return await query
            .OrderBy(a => a.Id)
            .Select(a => new ApplicantMatchCandidate(a.CandidateId, a.JobPostingId, a.ResumeId))
            .ToListAsync(cancellationToken);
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
                a => a.Id == applicationId && a.JobPosting.CompanyProfileId == companyProfileId
                    && !a.IsSynthetic
                    && !(a.Candidate.User.Email != null && a.Candidate.User.Email.EndsWith("@example.invalid")),
                cancellationToken);

    public async Task<Application?> GetOwnedForUpdateAsync(
        int companyProfileId,
        int applicationId,
        CancellationToken cancellationToken = default)
    {
        // Always read the persisted row, never a stale same-circuit
        // identity-map copy: a candidate may have withdrawn (or an employer
        // rejected) here between calls on this scoped context, and callers
        // guard on CurrentStatus. Only an Unchanged tracked row is detached
        // (and refreshed). A tracked row with pending changes
        // (Added/Modified/Deleted) is left exactly as-is — the query below
        // identity-resolves to it, preserving the caller's pending work
        // instead of silently discarding it. Pending dependents (Added,
        // Modified or Deleted histories/interviews on this context) are
        // snapshotted first and restored if detaching the application
        // cascade-detaches them, so unrelated pending changes survive.
        var tracked = db.ChangeTracker.Entries<Application>()
            .FirstOrDefault(entry => entry.Entity.Id == applicationId);
        if (tracked is not null && tracked.State == EntityState.Unchanged)
            DetachPreservingPendingChanges(tracked);

        return await db.Applications
            .Include(a => a.JobPosting)
            .Include(a => a.Candidate)
            .FirstOrDefaultAsync(
                a => a.Id == applicationId && a.JobPosting.CompanyProfileId == companyProfileId
                    && !a.IsSynthetic
                    && !(a.Candidate.User.Email != null && a.Candidate.User.Email.EndsWith("@example.invalid")),
                cancellationToken);
    }

    // Detaching an entity can cascade-detach other tracked entities on this
    // context (dependents of the detached row). Snapshot every pending
    // change (Added/Modified/Deleted) except the entity being detached and
    // restore any that the detach cascade-detached, so unrelated pending
    // work on a shared scoped context is never silently discarded. The
    // detached entity itself is excluded: its tracked copy is superseded by
    // the database-side CAS/lock this repository just executed.
    private List<(object Entity, EntityState State)> SnapshotPendingChanges(object excludedEntity) =>
        db.ChangeTracker.Entries()
            .Where(entry => entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted
                && !ReferenceEquals(entry.Entity, excludedEntity))
            .Select(entry => (entry.Entity, entry.State))
            .ToList();

    private void RestorePendingChanges(List<(object Entity, EntityState State)> pending)
    {
        foreach (var (entity, state) in pending)
            if (db.Entry(entity).State == EntityState.Detached)
                db.Entry(entity).State = state;
    }

    private void DetachPreservingPendingChanges(EntityEntry entry)
    {
        var pending = SnapshotPendingChanges(entry.Entity);
        entry.State = EntityState.Detached;
        RestorePendingChanges(pending);
    }

    public async Task<bool> TryLockOwnedApplicationAsync(
        int companyProfileId,
        int applicationId,
        ApplicationStatus expectedStatus,
        CancellationToken cancellationToken = default,
        DateTime? expectedAppliedAt = null)
    {
        // The caller must already be inside its transaction: on both providers
        // the lock taken here is held until that transaction ends, which is
        // what serializes this call against a concurrent withdrawal/rejection
        // (both of those CAS the application row before touching interviews,
        // so whichever side locks first wins and the loser's conditional
        // write/locking read then evaluates the winner's committed status).
        if ((db.Database.ProviderName?.Contains("MySql", StringComparison.OrdinalIgnoreCase)) == true)
        {
            // MySQL: SELECT ... FOR UPDATE is a current read — it waits for an
            // in-flight status writer to commit, then reads the latest
            // committed status and holds the row lock to commit. A same-value
            // conditional UPDATE cannot verify the match here: MySQL reports
            // rows *changed* (unless CLIENT_FOUND_ROWS), so a matched but
            // unchanged update can report 0 affected rows.
            // expectedAppliedAt is the cycle marker: a revival refreshes
            // AppliedAt, so a stale pre-withdrawal read loses this lock even
            // when the status alone matches again (Pending after re-apply).
            var statuses = expectedAppliedAt.HasValue
                ? await db.Database.SqlQueryRaw<ApplicationStatus>(
                        "SELECT CurrentStatus FROM Applications WHERE Id = @p0 AND AppliedAt = @p2 AND EXISTS (SELECT 1 FROM JobPostings AS j WHERE j.Id = Applications.JobPostingId AND j.CompanyProfileId = @p1) FOR UPDATE",
                        applicationId, companyProfileId, expectedAppliedAt.Value)
                    .ToListAsync(cancellationToken)
                : await db.Database.SqlQueryRaw<ApplicationStatus>(
                    "SELECT CurrentStatus FROM Applications WHERE Id = @p0 AND EXISTS (SELECT 1 FROM JobPostings AS j WHERE j.Id = Applications.JobPostingId AND j.CompanyProfileId = @p1) FOR UPDATE",
                    applicationId, companyProfileId)
                .ToListAsync(cancellationToken);
            return statuses.Count == 1 && statuses[0] == expectedStatus;
        }

        // SQLite: this conditional update is the transaction's first write, so
        // it takes the database write lock until commit, serializing competing
        // status writers (they wait on the busy timeout, then evaluate the
        // winner's committed row). SQLite counts rows matched by an UPDATE
        // even when the assigned value is unchanged, so the affected count is
        // authoritative here — unlike MySQL above.
        var lockQuery = db.Applications
            .Where(application => application.Id == applicationId
                && application.JobPosting.CompanyProfileId == companyProfileId
                && application.CurrentStatus == expectedStatus);
        if (expectedAppliedAt.HasValue)
            lockQuery = lockQuery.Where(application => application.AppliedAt == expectedAppliedAt.Value);
        var affected = await lockQuery
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(application => application.CurrentStatus, expectedStatus),
                cancellationToken);

        // Detach the tracked copy (as in TryUpdateApplicationStatusAsync) so a
        // later SaveChanges on this context cannot replay a stale row — but
        // only when it is Unchanged. A Modified tracked application carries
        // the caller's pending edits (preserved deliberately by
        // GetOwnedForUpdateAsync): this lock writes the same status value it
        // matched, so there is nothing to supersede; detaching would silently
        // discard those edits. Leaving it tracked lets the caller's save
        // persist them (the status property itself is unchanged, so nothing
        // stale can replay).
        var tracked = db.ChangeTracker.Entries<Application>()
            .FirstOrDefault(entry => entry.Entity.Id == applicationId);
        if (tracked is not null && tracked.State == EntityState.Unchanged)
            DetachPreservingPendingChanges(tracked);

        return affected == 1;
    }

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

    public async Task<bool> IsUserActiveLockedAsync(string userId, CancellationToken cancellationToken = default)
    {
        // Caller must already be inside its transaction. On MySQL a
        // SELECT … FOR UPDATE current read waits for an in-flight
        // deactivation to commit, then reads the latest IsActive and holds
        // the user-row lock to commit, so no deactivation can land between
        // this recheck and commit. Elsewhere (SQLite) a same-value
        // conditional update is this transaction's write on the user row:
        // it serializes against writers and the following read sees the
        // transaction's own state under the held write lock.
        if ((db.Database.ProviderName?.Contains("MySql", StringComparison.OrdinalIgnoreCase)) == true)
        {
            var flags = await db.Database.SqlQueryRaw<bool>(
                    "SELECT IsActive FROM AspNetUsers WHERE Id = @p0 FOR UPDATE", userId)
                .ToListAsync(cancellationToken);
            return flags.Count == 1 && flags[0];
        }

        await db.Users
            .Where(user => user.Id == userId)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(user => user.IsActive, user => user.IsActive),
                cancellationToken);
        return await db.Users.AsNoTracking().AnyAsync(
            user => user.Id == userId && user.IsActive,
            cancellationToken);
    }

    public async Task<int> GetCycleStartInterviewIdAsync(
        int applicationId,
        CancellationToken cancellationToken = default)
    {
        var marker = await db.ApplicationStatusHistories
            .AsNoTracking()
            .Where(history => history.ApplicationId == applicationId
                && history.Notes == ApplicationStatusHistory.ResubmittedNote)
            .OrderByDescending(history => history.Id)
            .Select(history => (int?)history.Id)
            .FirstOrDefaultAsync(cancellationToken);
        return marker ?? 0;
    }

    public async Task<ApplicationStatusCasResult> TryUpdateApplicationStatusAsync(
        int companyProfileId,
        int applicationId,
        ApplicationStatus expectedStatus,
        ApplicationStatus targetStatus,
        CancellationToken cancellationToken = default,
        DateTime? expectedAppliedAt = null)
    {
        // expectedAppliedAt scopes the CAS to the cycle the caller read:
        // a revival (Withdrawn/Rejected row revived to Pending) refreshes
        // AppliedAt, so a stale employer CAS from the prior cycle loses
        // even though the status matches again.
        var casQuery = db.Applications
            .Where(application => application.Id == applicationId
                && application.JobPosting.CompanyProfileId == companyProfileId
                && application.CurrentStatus == expectedStatus);
        if (expectedAppliedAt.HasValue)
            casQuery = casQuery.Where(application => application.AppliedAt == expectedAppliedAt.Value);
        var affected = await casQuery
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(application => application.CurrentStatus, targetStatus),
                cancellationToken);

        // Detach on a lost CAS too: the next call on this scoped context must
        // read the winning status instead of replaying the stale expected value.
        ApplicationStatusSync? sync = null;
        var tracked = db.ChangeTracker.Entries<Application>()
            .FirstOrDefault(entry => entry.Entity.Id == applicationId);
        if (tracked is not null && tracked.State == EntityState.Unchanged)
        {
            DetachPreservingPendingChanges(tracked);
        }
        else if (tracked is not null && tracked.State == EntityState.Modified)
        {
            // The tracked row carries pending edits the CAS did not supersede
            // (only CurrentStatus was written, by this CAS or the winner).
            // Keep the row tracked so those edits survive, but sync the status
            // property to the database value (current + original) so a later
            // SaveChanges cannot replay the stale expected status over the
            // CAS result. Capture the pre-sync values first so a caller whose
            // transaction rolls back can restore this exact tracking state via
            // RestoreApplicationStatusSyncAsync. If the row no longer exists,
            // detach as before.
            var statusProperty = tracked.Property(application => application.CurrentStatus);
            sync = new ApplicationStatusSync(
                tracked.Entity,
                (ApplicationStatus)statusProperty.OriginalValue!,
                (ApplicationStatus)statusProperty.CurrentValue!);
            var databaseStatus = await db.Applications.AsNoTracking()
                .Where(application => application.Id == applicationId)
                .Select(application => (ApplicationStatus?)application.CurrentStatus)
                .FirstOrDefaultAsync(cancellationToken);
            if (databaseStatus is null)
            {
                DetachPreservingPendingChanges(tracked);
                sync = null;
            }
            else
            {
                statusProperty.OriginalValue = databaseStatus.Value;
                statusProperty.CurrentValue = databaseStatus.Value;
            }
        }
        // Added/Deleted tracked rows are left exactly as-is (pending
        // insert/delete preserved); the CAS above only touched persisted rows.

        return new ApplicationStatusCasResult(affected, sync);
    }

    public Task RestoreApplicationStatusSyncAsync(
        ApplicationStatusSync sync,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var entry = db.Entry(sync.TrackedApplication);
        if (entry.State == EntityState.Detached)
            return Task.CompletedTask;
        var statusProperty = entry.Property(application => application.CurrentStatus);
        statusProperty.OriginalValue = sync.OriginalValue;
        statusProperty.CurrentValue = sync.CurrentValue;
        return Task.CompletedTask;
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
        bool requireOpenApplication = false,
        CancellationToken cancellationToken = default)
    {
        var query = db.Interviews
            .Where(interview => interview.Id == interviewId
                && interview.Application.JobPosting.CompanyProfileId == companyProfileId
                && interview.Revision == expectedRevision);
        // Write-time application guard for reschedule/complete: evaluated by
        // the database against the current application row, so a withdrawal or
        // rejection landing after the caller's read still loses this update
        // even if the interview revision is unchanged. Plain cancellation
        // passes requireOpenApplication: false — cancelling is cleanup.
        if (requireOpenApplication)
        {
            query = query.Where(interview => interview.Application.CurrentStatus != ApplicationStatus.Offered
                && interview.Application.CurrentStatus != ApplicationStatus.Rejected
                && interview.Application.CurrentStatus != ApplicationStatus.Withdrawn);
        }

        var affected = await query
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(interview => interview.Round, replacement.Round)
                .SetProperty(interview => interview.InterviewDate, replacement.InterviewDate)
                .SetProperty(interview => interview.LocationOrLink, replacement.LocationOrLink)
                .SetProperty(interview => interview.InterviewType, replacement.InterviewType)
                .SetProperty(interview => interview.Notes, replacement.Notes)
                .SetProperty(interview => interview.InternalNotes, replacement.InternalNotes)
                .SetProperty(interview => interview.Status, replacement.Status)
                .SetProperty(interview => interview.Revision, expectedRevision + 1),
                cancellationToken);

        // Detach on a lost CAS too: the next call on this scoped context must
        // read the winning revision instead of replaying the stale tracked row.
        var tracked = db.ChangeTracker.Entries<Interview>()
            .FirstOrDefault(entry => entry.Entity.Id == interviewId);
        if (tracked is not null)
            DetachPreservingPendingChanges(tracked);

        return affected;
    }

    public async Task<IReadOnlyList<InterviewCancellationSync>> CancelScheduledInterviewsAsync(
        int applicationId,
        CancellationToken cancellationToken = default)
    {
        await db.Interviews
            .Where(interview => interview.ApplicationId == applicationId
                && interview.Status == InterviewStatus.Scheduled)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(interview => interview.Status, InterviewStatus.Cancelled)
                .SetProperty(interview => interview.Revision, interview => interview.Revision + 1),
                cancellationToken);

        // The bulk update bypasses the tracker. For tracked rows whose
        // database status was Scheduled (original value), sync Status and
        // Revision to the values the bulk update just wrote (current +
        // original) so a later SaveChanges cannot replay stale values —
        // while preserving any other pending edits on those rows. Rows the
        // bulk update did not touch stay exactly as tracked: Completed/
        // Cancelled rows, rows whose pending edit moved them to Scheduled
        // (original status was not Scheduled), and Added rows (not yet in
        // the database at all). Pre-sync values are captured for caller
        // rollback restoration (RestoreInterviewCancellationSyncsAsync).
        var tracked = db.ChangeTracker.Entries<Interview>()
            .Where(entry => entry.Entity.ApplicationId == applicationId
                && entry.State is EntityState.Unchanged or EntityState.Modified
                && Equals(entry.Property(interview => interview.Status).OriginalValue, InterviewStatus.Scheduled))
            .ToArray();
        var syncs = new List<InterviewCancellationSync>();
        foreach (var entry in tracked)
        {
            var statusProperty = entry.Property(interview => interview.Status);
            var revisionProperty = entry.Property(interview => interview.Revision);
            // Capture pre-sync values for caller rollback restoration.
            syncs.Add(new InterviewCancellationSync(
                entry.Entity,
                (InterviewStatus)statusProperty.OriginalValue!,
                (InterviewStatus)statusProperty.CurrentValue!,
                (long)revisionProperty.OriginalValue!,
                (long)revisionProperty.CurrentValue!));
            var cancelledRevision = (long)revisionProperty.OriginalValue! + 1;
            statusProperty.OriginalValue = InterviewStatus.Cancelled;
            statusProperty.CurrentValue = InterviewStatus.Cancelled;
            revisionProperty.OriginalValue = cancelledRevision;
            revisionProperty.CurrentValue = cancelledRevision;
        }

        return syncs;
    }

    public Task RestoreInterviewCancellationSyncsAsync(
        IReadOnlyList<InterviewCancellationSync> syncs,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        foreach (var sync in syncs)
        {
            var entry = db.Entry(sync.TrackedInterview);
            if (entry.State == EntityState.Detached)
                continue;
            var statusProperty = entry.Property(interview => interview.Status);
            var revisionProperty = entry.Property(interview => interview.Revision);
            statusProperty.OriginalValue = sync.OriginalStatus;
            statusProperty.CurrentValue = sync.CurrentStatus;
            revisionProperty.OriginalValue = sync.OriginalRevision;
            revisionProperty.CurrentValue = sync.CurrentRevision;
        }

        return Task.CompletedTask;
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
