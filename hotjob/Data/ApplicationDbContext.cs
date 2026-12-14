using hotjob.Models;
using hotjob.Models.Admin;
using hotjob.Models.Billing;
using hotjob.Models.Application;
using hotjob.Models.Job;
using hotjob.Models.ML;
using hotjob.Models.Resume;
using hotjob.Models.Users;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace hotjob.Data;

/// <summary>EF Core context for the HotJob domain, including Identity.</summary>
/// <param name="options">DbContext options (connection string, provider).</param>
public class ApplicationDbContext(DbContextOptions<ApplicationDbContext> options) : IdentityDbContext<ApplicationUser>(options)
{
    public DbSet<Candidate> Candidates => Set<Candidate>();
    public DbSet<Employer> Employers => Set<Employer>();
    public DbSet<CompanyProfile> CompanyProfiles => Set<CompanyProfile>();
    public DbSet<Resume> Resumes => Set<Resume>();
    public DbSet<Education> Educations => Set<Education>();
    public DbSet<WorkExperience> WorkExperiences => Set<WorkExperience>();
    public DbSet<ResumeSkill> ResumeSkills => Set<ResumeSkill>();
    public DbSet<Skill> Skills => Set<Skill>();
    public DbSet<JobPosting> JobPostings => Set<JobPosting>();
    public DbSet<JobCategory> JobCategories => Set<JobCategory>();
    public DbSet<JobCategoryMapping> JobCategoryMappings => Set<JobCategoryMapping>();
    public DbSet<JobSkill> JobSkills => Set<JobSkill>();
    public DbSet<Application> Applications => Set<Application>();
    public DbSet<ApplicationStatusHistory> ApplicationStatusHistories => Set<ApplicationStatusHistory>();
    public DbSet<Interview> Interviews => Set<Interview>();
    public DbSet<Review> Reviews => Set<Review>();
    public DbSet<ReviewReport> ReviewReports => Set<ReviewReport>();
    public DbSet<SavedJob> SavedJobs => Set<SavedJob>();
    public DbSet<Notification> Notifications => Set<Notification>();
    public DbSet<NotificationBroadcast> NotificationBroadcasts => Set<NotificationBroadcast>();
    public DbSet<MatchScore> MatchScores => Set<MatchScore>();
    public DbSet<ModelTrainingLog> ModelTrainingLogs => Set<ModelTrainingLog>();
    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();
    public DbSet<Plan> Plans => Set<Plan>();
    public DbSet<Payment> Payments => Set<Payment>();
    public DbSet<AdminAuditLog> AdminAuditLogs => Set<AdminAuditLog>();

    /// <summary>Configures relationships, delete behaviors, indexes and column precision.</summary>
    /// <param name="modelBuilder">Fluent API builder.</param>
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<ApplicationUser>()
            .HasMany(x => x.Notifications).WithOne(x => x.User).HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<Candidate>().HasOne(x => x.User).WithOne(x => x.Candidate).HasForeignKey<Candidate>(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<Candidate>().HasIndex(x => x.UserId).IsUnique();
        // Sentinel true: an explicit false on a new candidate is still written; true defers to the DB default.
        modelBuilder.Entity<Candidate>().Property(x => x.JobAlertsEnabled).HasDefaultValue(true).HasSentinel(true);

        modelBuilder.Entity<Employer>().HasOne(x => x.User).WithOne(x => x.Employer).HasForeignKey<Employer>(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<Employer>().HasIndex(x => x.UserId).IsUnique();
        modelBuilder.Entity<Employer>().Property(x => x.IsActive).HasDefaultValue(true);
        // ponytail: Restrict (not Cascade) so deleting a company never deletes Identity users.
        modelBuilder.Entity<Employer>().HasOne(x => x.Company).WithMany(x => x.Employers).HasForeignKey(x => x.CompanyProfileId).OnDelete(DeleteBehavior.Restrict);

        modelBuilder.Entity<CompanyProfile>()
            .HasOne(x => x.VerifiedBy).WithMany().HasForeignKey(x => x.VerifiedByAdminId).OnDelete(DeleteBehavior.SetNull);
        modelBuilder.Entity<CompanyProfile>()
            .HasIndex(x => x.CompanyName).IsUnique();
        modelBuilder.Entity<CompanyProfile>().Property(x => x.IsActive).HasDefaultValue(true);

        // IsActive means "not suspended by an admin", so a row nobody touched must be active. The column
        // was first added with DEFAULT 0 (20261018151155), which hid every job; the database default now
        // matches the CLR default. Sentinel true: EF omits only a true value on insert, so an explicit
        // false is still written instead of being replaced by the database default.
        modelBuilder.Entity<CompanyProfile>().Property(x => x.IsActive).HasDefaultValue(true).HasSentinel(true);
        modelBuilder.Entity<Employer>().Property(x => x.IsActive).HasDefaultValue(true).HasSentinel(true);

        modelBuilder.Entity<Resume>().HasOne(x => x.Candidate).WithMany(x => x.Resumes).HasForeignKey(x => x.CandidateId).OnDelete(DeleteBehavior.Cascade);
        // One primary per candidate, portable to MySQL (no partial indexes there): a virtual generated
        // column carries CandidateId only for the primary row; NULLs stay distinct in the unique index.
        // Virtual (not stored) because MySQL 8.0 rejects ADD ... STORED on a table whose child FKs use
        // ON DELETE CASCADE (ER_CANT_CREATE_TABLE/1215); InnoDB still indexes virtual columns.
        // Backfill before migration: demote duplicate primaries per candidate (keep the earliest) first.
        var primaryColumnSql = Database.ProviderName is { } provider && provider.Contains("MySql")
            ? "CASE WHEN `IsPrimary` = 1 THEN `CandidateId` ELSE NULL END"
            : "CASE WHEN \"IsPrimary\" = 1 THEN \"CandidateId\" ELSE NULL END";
        modelBuilder.Entity<Resume>().Property(x => x.PrimaryCandidateId).HasComputedColumnSql(primaryColumnSql, stored: false);
        modelBuilder.Entity<Resume>().HasIndex(x => x.PrimaryCandidateId).IsUnique();
        modelBuilder.Entity<Education>().HasOne(x => x.Resume).WithMany(x => x.Educations).HasForeignKey(x => x.ResumeId).OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<WorkExperience>().HasOne(x => x.Resume).WithMany(x => x.WorkExperiences).HasForeignKey(x => x.ResumeId).OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<ResumeSkill>().HasKey(x => new { x.ResumeId, x.SkillId });
        modelBuilder.Entity<ResumeSkill>().HasOne(x => x.Resume).WithMany(x => x.ResumeSkills).HasForeignKey(x => x.ResumeId).OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<ResumeSkill>().HasOne(x => x.Skill).WithMany(x => x.ResumeSkills).HasForeignKey(x => x.SkillId).OnDelete(DeleteBehavior.Restrict);

        modelBuilder.Entity<Skill>().HasIndex(x => x.Name).IsUnique();
        modelBuilder.Entity<JobCategory>().HasIndex(x => x.Name).IsUnique();

        modelBuilder.Entity<JobPosting>().HasOne(x => x.Company).WithMany(x => x.JobPostings).HasForeignKey(x => x.CompanyProfileId).OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<JobPosting>().HasOne(x => x.CreatedBy).WithMany(x => x.CreatedJobs).HasForeignKey(x => x.CreatedByEmployerId).OnDelete(DeleteBehavior.SetNull);
        modelBuilder.Entity<JobPosting>().HasOne(x => x.ReviewedBy).WithMany().HasForeignKey(x => x.ReviewedByAdminId).OnDelete(DeleteBehavior.SetNull);
        modelBuilder.Entity<JobPosting>().HasOne(x => x.ModeratedBy).WithMany().HasForeignKey(x => x.ModeratedByAdminId).OnDelete(DeleteBehavior.SetNull);
        modelBuilder.Entity<JobPosting>().Property(x => x.SalaryMin).HasPrecision(18, 2);
        modelBuilder.Entity<JobPosting>().Property(x => x.SalaryMax).HasPrecision(18, 2);
        // SQLite stores decimals as TEXT, so compare CASTed values there; MySQL compares decimals natively.
        // Migrated databases get no enforcement until the consolidated migration lands; validate legacy
        // rows first (salary range, rating 1-5, payment shape) or the migration will fail.
        var salaryRangeSql = Database.ProviderName is { } salaryProvider && salaryProvider.Contains("MySql")
            ? "SalaryMin IS NULL OR SalaryMax IS NULL OR SalaryMin <= SalaryMax"
            : "SalaryMin IS NULL OR SalaryMax IS NULL OR CAST(SalaryMin AS REAL) <= CAST(SalaryMax AS REAL)";
        modelBuilder.Entity<JobPosting>().ToTable(table =>
            table.HasCheckConstraint("CK_JobPostings_SalaryRange", salaryRangeSql));

        modelBuilder.Entity<JobCategoryMapping>().HasKey(x => new { x.JobPostingId, x.JobCategoryId });
        modelBuilder.Entity<JobCategoryMapping>().HasOne(x => x.JobPosting).WithMany(x => x.CategoryMappings).HasForeignKey(x => x.JobPostingId).OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<JobCategoryMapping>().HasOne(x => x.Category).WithMany(x => x.Mappings).HasForeignKey(x => x.JobCategoryId).OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<JobSkill>().HasKey(x => new { x.JobPostingId, x.SkillId });
        modelBuilder.Entity<JobSkill>().HasOne(x => x.JobPosting).WithMany(x => x.JobSkills).HasForeignKey(x => x.JobPostingId).OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<JobSkill>().HasOne(x => x.Skill).WithMany(x => x.JobSkills).HasForeignKey(x => x.SkillId).OnDelete(DeleteBehavior.Restrict);

        // ponytail: unique per (Job, Candidate) — same candidate re-applying with another resume is still one application.
        modelBuilder.Entity<Application>().HasOne(x => x.JobPosting).WithMany(x => x.Applications).HasForeignKey(x => x.JobPostingId).OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<Application>().HasOne(x => x.Resume).WithMany(x => x.Applications).HasForeignKey(x => x.ResumeId).OnDelete(DeleteBehavior.Restrict);
        modelBuilder.Entity<Application>().HasOne(x => x.Candidate).WithMany(x => x.Applications).HasForeignKey(x => x.CandidateId).OnDelete(DeleteBehavior.Restrict);
        modelBuilder.Entity<Application>().HasIndex(x => new { x.JobPostingId, x.CandidateId }).IsUnique();
        // Existing rows predate cycle tracking and belong to the first cycle.
        modelBuilder.Entity<Application>().Property(x => x.Cycle).HasDefaultValue(1);

        modelBuilder.Entity<ApplicationStatusHistory>().HasOne(x => x.Application).WithMany(x => x.StatusHistory).HasForeignKey(x => x.ApplicationId).OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<ApplicationStatusHistory>().HasOne(x => x.ChangedBy).WithMany().HasForeignKey(x => x.ChangedByUserId).OnDelete(DeleteBehavior.SetNull);

        modelBuilder.Entity<Interview>().HasOne(x => x.Application).WithMany(x => x.Interviews).HasForeignKey(x => x.ApplicationId).OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<Interview>().Property(x => x.Round).HasDefaultValue(1);
        modelBuilder.Entity<Interview>().Property(x => x.Revision).HasDefaultValue(0L);
        // Existing interviews predate cycle tracking and belong to the first cycle.
        modelBuilder.Entity<Interview>().Property(x => x.Cycle).HasDefaultValue(1);

        modelBuilder.Entity<Review>().HasOne(x => x.Company).WithMany(x => x.Reviews).HasForeignKey(x => x.CompanyProfileId).OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<Review>().HasOne(x => x.Candidate).WithMany(x => x.Reviews).HasForeignKey(x => x.CandidateId).OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<Review>().HasOne(x => x.DeletedBy).WithMany().HasForeignKey(x => x.DeletedByAdminId).OnDelete(DeleteBehavior.SetNull);
        modelBuilder.Entity<Review>().HasIndex(x => new { x.CompanyProfileId, x.CandidateId }).IsUnique();
        modelBuilder.Entity<Review>().ToTable(table =>
            table.HasCheckConstraint("CK_Reviews_RatingScore", "RatingScore >= 1 AND RatingScore <= 5"));

        modelBuilder.Entity<ReviewReport>().HasOne(x => x.Review).WithMany(x => x.Reports).HasForeignKey(x => x.ReviewId).OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<ReviewReport>().HasOne(x => x.Reporter).WithMany().HasForeignKey(x => x.ReporterUserId).OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<ReviewReport>().HasOne(x => x.ResolvedBy).WithMany().HasForeignKey(x => x.ResolvedByAdminId).OnDelete(DeleteBehavior.SetNull);
        // One report per user per review; the queue is read by status, oldest first.
        modelBuilder.Entity<ReviewReport>().HasIndex(x => new { x.ReviewId, x.ReporterUserId }).IsUnique();
        modelBuilder.Entity<ReviewReport>().HasIndex(x => new { x.Status, x.CreatedAt });

        modelBuilder.Entity<SavedJob>().HasKey(x => new { x.CandidateId, x.JobPostingId });
        modelBuilder.Entity<SavedJob>().HasOne(x => x.Candidate).WithMany(x => x.SavedJobs).HasForeignKey(x => x.CandidateId).OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<SavedJob>().HasOne(x => x.JobPosting).WithMany(x => x.SavedBy).HasForeignKey(x => x.JobPostingId).OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<Notification>().HasIndex(x => new { x.UserId, x.IsRead });
        modelBuilder.Entity<Notification>().HasIndex(x => new { x.UserId, x.Kind, x.CreatedAt });
        // Portable JobAlert-only uniqueness: a virtual generated column carries the job id
        // for JobAlert rows and NULL for every other kind (NULLs stay distinct), so other
        // kinds may repeat for the same job on MySQL and SQLite alike. The service also
        // checks first. Migration DDL (MySQL): ADD COLUMN JobAlertJobKey int NULL
        // GENERATED ALWAYS AS (CASE WHEN Kind = 'JobAlert' THEN RelatedJobPostingId
        // ELSE NULL END) VIRTUAL, drop the old (UserId, Kind, RelatedJobPostingId) unique
        // index, then CREATE UNIQUE INDEX on (UserId, JobAlertJobKey).
        // Virtual rather than stored: MySQL 8.0 rejects ADD ... STORED here the same way as
        // PrimaryCandidateId above (child FKs with ON DELETE CASCADE).
        modelBuilder.Entity<Notification>()
            .Property(x => x.JobAlertJobKey)
            .HasComputedColumnSql(
                "CASE WHEN Kind = 'JobAlert' THEN RelatedJobPostingId ELSE NULL END",
                stored: false);
        modelBuilder.Entity<Notification>()
            .HasIndex(x => new { x.UserId, x.JobAlertJobKey })
            .IsUnique();
        modelBuilder.Entity<Notification>()
            .HasOne(x => x.RelatedJob).WithMany().HasForeignKey(x => x.RelatedJobPostingId)
            .OnDelete(DeleteBehavior.SetNull);
        // ponytail: NULL BroadcastId stays repeatable; a referenced submission cannot be deleted.
        modelBuilder.Entity<Notification>()
            .HasOne(x => x.Broadcast).WithMany().HasForeignKey(x => x.BroadcastId)
            .OnDelete(DeleteBehavior.Restrict);
        modelBuilder.Entity<Notification>().HasIndex(x => new { x.UserId, x.BroadcastId }).IsUnique();
        modelBuilder.Entity<Notification>().HasIndex(x => new { x.UserId, x.CreatedAt, x.Id });

        modelBuilder.Entity<NotificationBroadcast>()
            .HasIndex(x => new { x.AdminUserId, x.RequestId }).IsUnique();

        modelBuilder.Entity<MatchScore>().HasKey(x => new { x.JobPostingId, x.ResumeId });
        modelBuilder.Entity<MatchScore>().HasOne(x => x.JobPosting).WithMany(x => x.MatchScores).HasForeignKey(x => x.JobPostingId).OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<MatchScore>().HasOne(x => x.Resume).WithMany(x => x.MatchScores).HasForeignKey(x => x.ResumeId).OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<ModelTrainingLog>().HasOne(x => x.TrainedBy).WithMany().HasForeignKey(x => x.TrainedByUserId).OnDelete(DeleteBehavior.SetNull);
        modelBuilder.Entity<ModelTrainingLog>().HasIndex(x => new { x.IsActive, x.TrainedAt });

        modelBuilder.Entity<RefreshToken>()
            .HasOne(x => x.User).WithMany(x => x.RefreshTokens).HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<RefreshToken>().HasIndex(x => x.TokenHash).IsUnique();
        modelBuilder.Entity<RefreshToken>().HasIndex(x => new { x.UserId, x.RevokedAtUtc });

        modelBuilder.Entity<AdminAuditLog>().HasIndex(x => x.CreatedAt).IsDescending(true);
        modelBuilder.Entity<AdminAuditLog>().HasIndex(x => x.AdminUserId);
        modelBuilder.Entity<AdminAuditLog>().HasIndex(x => x.Action);

        ConfigureBilling(modelBuilder);
    }

    // ponytail: every Payment FK is Restrict or SetNull — deleting a company/user/plan must not erase billing history,
    // and deleting a job only detaches it (SetNull) so jobs stay deletable.
    private static void ConfigureBilling(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Plan>(plan =>
        {
            plan.HasIndex(x => x.Code).IsUnique();
            plan.Property(x => x.Price).HasPrecision(18, 0);
        });

        modelBuilder.Entity<CompanyProfile>()
            .HasOne(x => x.Plan).WithMany().HasForeignKey(x => x.PlanId).OnDelete(DeleteBehavior.Restrict);
        modelBuilder.Entity<Candidate>()
            .HasOne(x => x.PremiumPlan).WithMany().HasForeignKey(x => x.PremiumPlanId).OnDelete(DeleteBehavior.Restrict);
        modelBuilder.Entity<JobPosting>().HasIndex(x => x.FeaturedUntil);
        // Status-first lookups: expiry sweep (Published, ExpiryDate <= now), admin approval queue
        // (?status=PendingApproval) and public browse (Published, ExpiryDate > now).
        modelBuilder.Entity<JobPosting>().HasIndex(x => new { x.Status, x.ExpiryDate });

        modelBuilder.Entity<Payment>(payment =>
        {
            payment.Property(x => x.Amount).HasPrecision(18, 0);
            // Purpose values: 0=EmployerPlan, 1=EmployerFeatured, 2=CandidatePremium. JobPostingId is not
            // part of the check: MySQL rejects a CHECK on a column whose FK uses ON DELETE SET NULL
            // ("needed in a foreign key constraint ... referential action"). The SetNull FK below still
            // clears it when a job is deleted; the service is responsible for only setting it on Purpose=1.
            payment.ToTable(table => table.HasCheckConstraint("CK_Payments_PurposeShape",
                "(Purpose = 0 AND CompanyProfileId IS NOT NULL AND PlanId IS NOT NULL AND CandidateId IS NULL) " +
                "OR (Purpose = 1 AND CompanyProfileId IS NOT NULL AND CandidateId IS NULL AND PlanId IS NULL) " +
                "OR (Purpose = 2 AND CandidateId IS NOT NULL AND PlanId IS NOT NULL AND CompanyProfileId IS NULL)"));
            payment.HasIndex(x => x.VnpTxnRef).IsUnique();
            // Nulls stay distinct (VNPay rows and keyless manual grants may repeat); a supplied
            // manual-grant idempotency key can only ever be recorded once.
            payment.HasIndex(x => x.ManualGrantIdempotencyKey).IsUnique();
            payment.HasIndex(x => new { x.Status, x.PaidAt });
            payment.HasIndex(x => x.CompanyProfileId);
            payment.HasIndex(x => x.CandidateId);
            payment.HasIndex(x => x.PayerUserId);
            payment.HasIndex(x => x.JobPostingId);

            // ponytail: Status is a concurrency token so a SaveChanges "Pending -> Paid" claim becomes
            // UPDATE ... WHERE Id = @id AND Status = @original; a second concurrent delivery loses (contract D5).
            payment.Property(x => x.Status).IsConcurrencyToken();

            payment.HasOne(x => x.PayerUser).WithMany().HasForeignKey(x => x.PayerUserId).OnDelete(DeleteBehavior.Restrict);
            payment.HasOne(x => x.Company).WithMany().HasForeignKey(x => x.CompanyProfileId).OnDelete(DeleteBehavior.Restrict);
            payment.HasOne(x => x.Candidate).WithMany().HasForeignKey(x => x.CandidateId).OnDelete(DeleteBehavior.Restrict);
            payment.HasOne(x => x.Plan).WithMany().HasForeignKey(x => x.PlanId).OnDelete(DeleteBehavior.Restrict);
            payment.HasOne(x => x.JobPosting).WithMany().HasForeignKey(x => x.JobPostingId).OnDelete(DeleteBehavior.SetNull);
        });
    }
}
