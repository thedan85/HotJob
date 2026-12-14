using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace hotjob.Migrations
{
    /// <inheritdoc />
    public partial class ConsolidatedAuditFixes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Notifications_UserId_Kind_RelatedJobPostingId",
                table: "Notifications");

            migrationBuilder.AddColumn<int>(
                name: "DurationDaysSnapshot",
                table: "Payments",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "RefundLeaseExpiresAt",
                table: "Payments",
                type: "datetime(6)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "VnpRefundRequestId",
                table: "Payments",
                type: "varchar(32)",
                maxLength: 32,
                nullable: true)
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.AddColumn<bool>(
                name: "IsSynthetic",
                table: "ModelTrainingLogs",
                type: "tinyint(1)",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "IsTrusted",
                table: "ModelTrainingLogs",
                type: "tinyint(1)",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "ModelFileHash",
                table: "ModelTrainingLogs",
                type: "varchar(64)",
                maxLength: 64,
                nullable: true)
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.AddColumn<int>(
                name: "AlertsFanOutAttempts",
                table: "JobPostings",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTime>(
                name: "AlertsFanOutCompletedAt",
                table: "JobPostings",
                type: "datetime(6)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "InternalNotes",
                table: "Interviews",
                type: "varchar(2000)",
                maxLength: 2000,
                nullable: true)
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.AddColumn<string>(
                name: "InternalNotes",
                table: "ApplicationStatusHistories",
                type: "varchar(1000)",
                maxLength: 1000,
                nullable: true)
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.AddColumn<bool>(
                name: "IsSynthetic",
                table: "Applications",
                type: "tinyint(1)",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "JobSnapshotJson",
                table: "Applications",
                type: "longtext",
                nullable: true)
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.AddColumn<int>(
                name: "PrimaryCandidateId",
                table: "Resumes",
                type: "int",
                nullable: true,
                computedColumnSql: "CASE WHEN `IsPrimary` = 1 THEN `CandidateId` ELSE NULL END",
                stored: true);

            migrationBuilder.AddColumn<int>(
                name: "JobAlertJobKey",
                table: "Notifications",
                type: "int",
                nullable: true,
                computedColumnSql: "CASE WHEN Kind = 'JobAlert' THEN RelatedJobPostingId ELSE NULL END",
                stored: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_Reviews_RatingScore",
                table: "Reviews",
                sql: "RatingScore >= 1 AND RatingScore <= 5");

            // Legacy rows may hold several primary resumes per candidate; keep the
            // newest primary before the unique computed-column index is created.
            migrationBuilder.Sql(@"
UPDATE Resumes r
JOIN (
    SELECT Id, ROW_NUMBER() OVER (
        PARTITION BY CandidateId ORDER BY CreatedAt DESC, Id DESC) AS rn
    FROM Resumes
    WHERE IsPrimary = 1
) ranked ON ranked.Id = r.Id
SET r.IsPrimary = 0
WHERE ranked.rn > 1;");

            migrationBuilder.CreateIndex(
                name: "IX_Resumes_PrimaryCandidateId",
                table: "Resumes",
                column: "PrimaryCandidateId",
                unique: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_Payments_PurposeShape",
                table: "Payments",
                sql: "(Purpose = 0 AND CompanyProfileId IS NOT NULL AND PlanId IS NOT NULL AND CandidateId IS NULL AND JobPostingId IS NULL) OR (Purpose = 1 AND CompanyProfileId IS NOT NULL AND CandidateId IS NULL AND PlanId IS NULL) OR (Purpose = 2 AND CandidateId IS NOT NULL AND PlanId IS NOT NULL AND CompanyProfileId IS NULL AND JobPostingId IS NULL)");

            migrationBuilder.CreateIndex(
                name: "IX_Notifications_UserId_JobAlertJobKey",
                table: "Notifications",
                columns: new[] { "UserId", "JobAlertJobKey" },
                unique: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_JobPostings_SalaryRange",
                table: "JobPostings",
                sql: "SalaryMin IS NULL OR SalaryMax IS NULL OR SalaryMin <= SalaryMax");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_Reviews_RatingScore",
                table: "Reviews");

            migrationBuilder.DropIndex(
                name: "IX_Resumes_PrimaryCandidateId",
                table: "Resumes");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Payments_PurposeShape",
                table: "Payments");

            migrationBuilder.DropIndex(
                name: "IX_Notifications_UserId_JobAlertJobKey",
                table: "Notifications");

            migrationBuilder.DropCheckConstraint(
                name: "CK_JobPostings_SalaryRange",
                table: "JobPostings");

            migrationBuilder.DropColumn(
                name: "PrimaryCandidateId",
                table: "Resumes");

            migrationBuilder.DropColumn(
                name: "JobAlertJobKey",
                table: "Notifications");

            migrationBuilder.DropColumn(
                name: "DurationDaysSnapshot",
                table: "Payments");

            migrationBuilder.DropColumn(
                name: "RefundLeaseExpiresAt",
                table: "Payments");

            migrationBuilder.DropColumn(
                name: "VnpRefundRequestId",
                table: "Payments");

            migrationBuilder.DropColumn(
                name: "IsSynthetic",
                table: "ModelTrainingLogs");

            migrationBuilder.DropColumn(
                name: "IsTrusted",
                table: "ModelTrainingLogs");

            migrationBuilder.DropColumn(
                name: "ModelFileHash",
                table: "ModelTrainingLogs");

            migrationBuilder.DropColumn(
                name: "AlertsFanOutAttempts",
                table: "JobPostings");

            migrationBuilder.DropColumn(
                name: "AlertsFanOutCompletedAt",
                table: "JobPostings");

            migrationBuilder.DropColumn(
                name: "InternalNotes",
                table: "Interviews");

            migrationBuilder.DropColumn(
                name: "InternalNotes",
                table: "ApplicationStatusHistories");

            migrationBuilder.DropColumn(
                name: "IsSynthetic",
                table: "Applications");

            migrationBuilder.DropColumn(
                name: "JobSnapshotJson",
                table: "Applications");

            migrationBuilder.CreateIndex(
                name: "IX_Notifications_UserId_Kind_RelatedJobPostingId",
                table: "Notifications",
                columns: new[] { "UserId", "Kind", "RelatedJobPostingId" },
                unique: true);
        }
    }
}
