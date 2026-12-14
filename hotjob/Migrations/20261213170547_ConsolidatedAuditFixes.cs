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
            // Tolerate schema drift: some databases already lack the legacy index
            // (history says applied, physical index absent), so drop only if present.
            migrationBuilder.Sql("SET @ef_idx_exists = (SELECT COUNT(*) FROM information_schema.STATISTICS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'Notifications' AND INDEX_NAME = 'IX_Notifications_UserId_Kind_RelatedJobPostingId');");
            migrationBuilder.Sql("SET @ef_stmt_sql = IF(@ef_idx_exists > 0, 'DROP INDEX `IX_Notifications_UserId_Kind_RelatedJobPostingId` ON `Notifications`', 'SELECT 1');");
            migrationBuilder.Sql("PREPARE ef_stmt FROM @ef_stmt_sql;");
            migrationBuilder.Sql("EXECUTE ef_stmt;");
            migrationBuilder.Sql("DEALLOCATE PREPARE ef_stmt;");

                        migrationBuilder.Sql("SET @ef_obj_exists = (SELECT COUNT(*) FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'Payments' AND COLUMN_NAME = 'DurationDaysSnapshot');");
            migrationBuilder.Sql("SET @ef_stmt_sql = IF(@ef_obj_exists = 0, 'ALTER TABLE `Payments` ADD COLUMN `DurationDaysSnapshot` int NULL', 'SELECT 1');");
            migrationBuilder.Sql("PREPARE ef_stmt FROM @ef_stmt_sql;");
            migrationBuilder.Sql("EXECUTE ef_stmt;");
            migrationBuilder.Sql("DEALLOCATE PREPARE ef_stmt;");

                        migrationBuilder.Sql("SET @ef_obj_exists = (SELECT COUNT(*) FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'Payments' AND COLUMN_NAME = 'RefundLeaseExpiresAt');");
            migrationBuilder.Sql("SET @ef_stmt_sql = IF(@ef_obj_exists = 0, 'ALTER TABLE `Payments` ADD COLUMN `RefundLeaseExpiresAt` datetime(6) NULL', 'SELECT 1');");
            migrationBuilder.Sql("PREPARE ef_stmt FROM @ef_stmt_sql;");
            migrationBuilder.Sql("EXECUTE ef_stmt;");
            migrationBuilder.Sql("DEALLOCATE PREPARE ef_stmt;");

                        migrationBuilder.Sql("SET @ef_obj_exists = (SELECT COUNT(*) FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'Payments' AND COLUMN_NAME = 'VnpRefundRequestId');");
            migrationBuilder.Sql("SET @ef_stmt_sql = IF(@ef_obj_exists = 0, 'ALTER TABLE `Payments` ADD COLUMN `VnpRefundRequestId` varchar(32) CHARACTER SET utf8mb4 NULL', 'SELECT 1');");
            migrationBuilder.Sql("PREPARE ef_stmt FROM @ef_stmt_sql;");
            migrationBuilder.Sql("EXECUTE ef_stmt;");
            migrationBuilder.Sql("DEALLOCATE PREPARE ef_stmt;");

                        migrationBuilder.Sql("SET @ef_obj_exists = (SELECT COUNT(*) FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'ModelTrainingLogs' AND COLUMN_NAME = 'IsSynthetic');");
            migrationBuilder.Sql("SET @ef_stmt_sql = IF(@ef_obj_exists = 0, 'ALTER TABLE `ModelTrainingLogs` ADD COLUMN `IsSynthetic` tinyint(1) NOT NULL DEFAULT 0', 'SELECT 1');");
            migrationBuilder.Sql("PREPARE ef_stmt FROM @ef_stmt_sql;");
            migrationBuilder.Sql("EXECUTE ef_stmt;");
            migrationBuilder.Sql("DEALLOCATE PREPARE ef_stmt;");

                        migrationBuilder.Sql("SET @ef_obj_exists = (SELECT COUNT(*) FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'ModelTrainingLogs' AND COLUMN_NAME = 'IsTrusted');");
            migrationBuilder.Sql("SET @ef_stmt_sql = IF(@ef_obj_exists = 0, 'ALTER TABLE `ModelTrainingLogs` ADD COLUMN `IsTrusted` tinyint(1) NOT NULL DEFAULT 0', 'SELECT 1');");
            migrationBuilder.Sql("PREPARE ef_stmt FROM @ef_stmt_sql;");
            migrationBuilder.Sql("EXECUTE ef_stmt;");
            migrationBuilder.Sql("DEALLOCATE PREPARE ef_stmt;");

                        migrationBuilder.Sql("SET @ef_obj_exists = (SELECT COUNT(*) FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'ModelTrainingLogs' AND COLUMN_NAME = 'ModelFileHash');");
            migrationBuilder.Sql("SET @ef_stmt_sql = IF(@ef_obj_exists = 0, 'ALTER TABLE `ModelTrainingLogs` ADD COLUMN `ModelFileHash` varchar(64) CHARACTER SET utf8mb4 NULL', 'SELECT 1');");
            migrationBuilder.Sql("PREPARE ef_stmt FROM @ef_stmt_sql;");
            migrationBuilder.Sql("EXECUTE ef_stmt;");
            migrationBuilder.Sql("DEALLOCATE PREPARE ef_stmt;");

                        migrationBuilder.Sql("SET @ef_obj_exists = (SELECT COUNT(*) FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'JobPostings' AND COLUMN_NAME = 'AlertsFanOutAttempts');");
            migrationBuilder.Sql("SET @ef_stmt_sql = IF(@ef_obj_exists = 0, 'ALTER TABLE `JobPostings` ADD COLUMN `AlertsFanOutAttempts` int NOT NULL DEFAULT 0', 'SELECT 1');");
            migrationBuilder.Sql("PREPARE ef_stmt FROM @ef_stmt_sql;");
            migrationBuilder.Sql("EXECUTE ef_stmt;");
            migrationBuilder.Sql("DEALLOCATE PREPARE ef_stmt;");

                        migrationBuilder.Sql("SET @ef_obj_exists = (SELECT COUNT(*) FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'JobPostings' AND COLUMN_NAME = 'AlertsFanOutCompletedAt');");
            migrationBuilder.Sql("SET @ef_stmt_sql = IF(@ef_obj_exists = 0, 'ALTER TABLE `JobPostings` ADD COLUMN `AlertsFanOutCompletedAt` datetime(6) NULL', 'SELECT 1');");
            migrationBuilder.Sql("PREPARE ef_stmt FROM @ef_stmt_sql;");
            migrationBuilder.Sql("EXECUTE ef_stmt;");
            migrationBuilder.Sql("DEALLOCATE PREPARE ef_stmt;");

                        migrationBuilder.Sql("SET @ef_obj_exists = (SELECT COUNT(*) FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'Interviews' AND COLUMN_NAME = 'InternalNotes');");
            migrationBuilder.Sql("SET @ef_stmt_sql = IF(@ef_obj_exists = 0, 'ALTER TABLE `Interviews` ADD COLUMN `InternalNotes` varchar(2000) CHARACTER SET utf8mb4 NULL', 'SELECT 1');");
            migrationBuilder.Sql("PREPARE ef_stmt FROM @ef_stmt_sql;");
            migrationBuilder.Sql("EXECUTE ef_stmt;");
            migrationBuilder.Sql("DEALLOCATE PREPARE ef_stmt;");

                        migrationBuilder.Sql("SET @ef_obj_exists = (SELECT COUNT(*) FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'ApplicationStatusHistories' AND COLUMN_NAME = 'InternalNotes');");
            migrationBuilder.Sql("SET @ef_stmt_sql = IF(@ef_obj_exists = 0, 'ALTER TABLE `ApplicationStatusHistories` ADD COLUMN `InternalNotes` varchar(1000) CHARACTER SET utf8mb4 NULL', 'SELECT 1');");
            migrationBuilder.Sql("PREPARE ef_stmt FROM @ef_stmt_sql;");
            migrationBuilder.Sql("EXECUTE ef_stmt;");
            migrationBuilder.Sql("DEALLOCATE PREPARE ef_stmt;");

                        migrationBuilder.Sql("SET @ef_obj_exists = (SELECT COUNT(*) FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'Applications' AND COLUMN_NAME = 'IsSynthetic');");
            migrationBuilder.Sql("SET @ef_stmt_sql = IF(@ef_obj_exists = 0, 'ALTER TABLE `Applications` ADD COLUMN `IsSynthetic` tinyint(1) NOT NULL DEFAULT 0', 'SELECT 1');");
            migrationBuilder.Sql("PREPARE ef_stmt FROM @ef_stmt_sql;");
            migrationBuilder.Sql("EXECUTE ef_stmt;");
            migrationBuilder.Sql("DEALLOCATE PREPARE ef_stmt;");

                        migrationBuilder.Sql("SET @ef_obj_exists = (SELECT COUNT(*) FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'Applications' AND COLUMN_NAME = 'JobSnapshotJson');");
            migrationBuilder.Sql("SET @ef_stmt_sql = IF(@ef_obj_exists = 0, 'ALTER TABLE `Applications` ADD COLUMN `JobSnapshotJson` longtext CHARACTER SET utf8mb4 NULL', 'SELECT 1');");
            migrationBuilder.Sql("PREPARE ef_stmt FROM @ef_stmt_sql;");
            migrationBuilder.Sql("EXECUTE ef_stmt;");
            migrationBuilder.Sql("DEALLOCATE PREPARE ef_stmt;");

                        migrationBuilder.Sql("SET @ef_obj_exists = (SELECT COUNT(*) FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'Resumes' AND COLUMN_NAME = 'PrimaryCandidateId');");
            migrationBuilder.Sql("SET @ef_stmt_sql = IF(@ef_obj_exists = 0, 'ALTER TABLE `Resumes` ADD COLUMN `PrimaryCandidateId` int GENERATED ALWAYS AS (CASE WHEN `IsPrimary` = 1 THEN `CandidateId` ELSE NULL END) VIRTUAL', 'SELECT 1');");
            migrationBuilder.Sql("PREPARE ef_stmt FROM @ef_stmt_sql;");
            migrationBuilder.Sql("EXECUTE ef_stmt;");
            migrationBuilder.Sql("DEALLOCATE PREPARE ef_stmt;");

                        migrationBuilder.Sql("SET @ef_obj_exists = (SELECT COUNT(*) FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'Notifications' AND COLUMN_NAME = 'JobAlertJobKey');");
            migrationBuilder.Sql("SET @ef_stmt_sql = IF(@ef_obj_exists = 0, 'ALTER TABLE `Notifications` ADD COLUMN `JobAlertJobKey` int NULL', 'SELECT 1');");
            migrationBuilder.Sql("PREPARE ef_stmt FROM @ef_stmt_sql;");
            migrationBuilder.Sql("EXECUTE ef_stmt;");
            migrationBuilder.Sql("DEALLOCATE PREPARE ef_stmt;");

            // MariaDB forbids GENERATED columns over FK columns (error 1901), so the
            // key is maintained by triggers instead where the column is not generated.
            // (FK SET NULL actions do not fire triggers; a stale key for a deleted job
            // is harmless because job ids are never reused.)
            migrationBuilder.Sql("SET @ef_obj_exists = (SELECT COUNT(*) FROM information_schema.TRIGGERS WHERE TRIGGER_SCHEMA = DATABASE() AND TRIGGER_NAME = 'TRG_Notifications_JobAlertJobKey_Insert' ) + (SELECT COUNT(*) FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'Notifications' AND COLUMN_NAME = 'JobAlertJobKey' AND EXTRA LIKE '%GENERATED%');");
            migrationBuilder.Sql("SET @ef_stmt_sql = IF(@ef_obj_exists = 0, 'CREATE TRIGGER `TRG_Notifications_JobAlertJobKey_Insert` BEFORE INSERT ON `Notifications` FOR EACH ROW SET NEW.`JobAlertJobKey` = CASE WHEN NEW.`Kind` = ''JobAlert'' THEN NEW.`RelatedJobPostingId` ELSE NULL END', 'SELECT 1');");
            migrationBuilder.Sql("PREPARE ef_stmt FROM @ef_stmt_sql;");
            migrationBuilder.Sql("EXECUTE ef_stmt;");
            migrationBuilder.Sql("DEALLOCATE PREPARE ef_stmt;");

            migrationBuilder.Sql("SET @ef_obj_exists = (SELECT COUNT(*) FROM information_schema.TRIGGERS WHERE TRIGGER_SCHEMA = DATABASE() AND TRIGGER_NAME = 'TRG_Notifications_JobAlertJobKey_Update' ) + (SELECT COUNT(*) FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'Notifications' AND COLUMN_NAME = 'JobAlertJobKey' AND EXTRA LIKE '%GENERATED%');");
            migrationBuilder.Sql("SET @ef_stmt_sql = IF(@ef_obj_exists = 0, 'CREATE TRIGGER `TRG_Notifications_JobAlertJobKey_Update` BEFORE UPDATE ON `Notifications` FOR EACH ROW SET NEW.`JobAlertJobKey` = CASE WHEN NEW.`Kind` = ''JobAlert'' THEN NEW.`RelatedJobPostingId` ELSE NULL END', 'SELECT 1');");
            migrationBuilder.Sql("PREPARE ef_stmt FROM @ef_stmt_sql;");
            migrationBuilder.Sql("EXECUTE ef_stmt;");
            migrationBuilder.Sql("DEALLOCATE PREPARE ef_stmt;");

                        migrationBuilder.Sql("SET @ef_obj_exists = (SELECT COUNT(*) FROM information_schema.TABLE_CONSTRAINTS WHERE CONSTRAINT_SCHEMA = DATABASE() AND TABLE_NAME = 'Reviews' AND CONSTRAINT_NAME = 'CK_Reviews_RatingScore');");
            migrationBuilder.Sql("SET @ef_stmt_sql = IF(@ef_obj_exists = 0, 'ALTER TABLE `Reviews` ADD CONSTRAINT `CK_Reviews_RatingScore` CHECK (RatingScore >= 1 AND RatingScore <= 5)', 'SELECT 1');");
            migrationBuilder.Sql("PREPARE ef_stmt FROM @ef_stmt_sql;");
            migrationBuilder.Sql("EXECUTE ef_stmt;");
            migrationBuilder.Sql("DEALLOCATE PREPARE ef_stmt;");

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

                        migrationBuilder.Sql("SET @ef_obj_exists = (SELECT COUNT(*) FROM information_schema.STATISTICS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'Resumes' AND INDEX_NAME = 'IX_Resumes_PrimaryCandidateId');");
            migrationBuilder.Sql("SET @ef_stmt_sql = IF(@ef_obj_exists = 0, 'CREATE UNIQUE INDEX `IX_Resumes_PrimaryCandidateId` ON `Resumes` (`PrimaryCandidateId`)', 'SELECT 1');");
            migrationBuilder.Sql("PREPARE ef_stmt FROM @ef_stmt_sql;");
            migrationBuilder.Sql("EXECUTE ef_stmt;");
            migrationBuilder.Sql("DEALLOCATE PREPARE ef_stmt;");

                        migrationBuilder.Sql("SET @ef_obj_exists = (SELECT COUNT(*) FROM information_schema.TABLE_CONSTRAINTS WHERE CONSTRAINT_SCHEMA = DATABASE() AND TABLE_NAME = 'Payments' AND CONSTRAINT_NAME = 'CK_Payments_PurposeShape') + (SELECT COUNT(*) FROM (SELECT VERSION() AS v) efv WHERE efv.v LIKE '%MariaDB%');");
            migrationBuilder.Sql("SET @ef_stmt_sql = IF(@ef_obj_exists = 0, 'ALTER TABLE `Payments` ADD CONSTRAINT `CK_Payments_PurposeShape` CHECK ((Purpose = 0 AND CompanyProfileId IS NOT NULL AND PlanId IS NOT NULL AND CandidateId IS NULL) OR (Purpose = 1 AND CompanyProfileId IS NOT NULL AND CandidateId IS NULL AND PlanId IS NULL) OR (Purpose = 2 AND CandidateId IS NOT NULL AND PlanId IS NOT NULL AND CompanyProfileId IS NULL))', 'SELECT 1');");
            migrationBuilder.Sql("PREPARE ef_stmt FROM @ef_stmt_sql;");
            migrationBuilder.Sql("EXECUTE ef_stmt;");
            migrationBuilder.Sql("DEALLOCATE PREPARE ef_stmt;");
            // MariaDB cannot use FK columns (JobPostingId) in CHECK constraints, so on
            // MariaDB the same rule is enforced by triggers; on MySQL the CHECK above
            // applies and the triggers are harmless duplicates. CREATE TRIGGER cannot
            // go through PREPARE, hence direct SQL with DROP IF EXISTS for re-runs.
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS `TRG_Payments_PurposeShape_Insert`;");
            migrationBuilder.Sql("CREATE TRIGGER `TRG_Payments_PurposeShape_Insert` BEFORE INSERT ON `Payments` FOR EACH ROW BEGIN IF NOT ((NEW.`Purpose` = 0 AND NEW.`CompanyProfileId` IS NOT NULL AND NEW.`PlanId` IS NOT NULL AND NEW.`CandidateId` IS NULL AND NEW.`JobPostingId` IS NULL) OR (NEW.`Purpose` = 1 AND NEW.`CompanyProfileId` IS NOT NULL AND NEW.`CandidateId` IS NULL AND NEW.`PlanId` IS NULL) OR (NEW.`Purpose` = 2 AND NEW.`CandidateId` IS NOT NULL AND NEW.`PlanId` IS NOT NULL AND NEW.`CompanyProfileId` IS NULL AND NEW.`JobPostingId` IS NULL)) THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'CK_Payments_PurposeShape violated'; END IF; END");

            migrationBuilder.Sql("DROP TRIGGER IF EXISTS `TRG_Payments_PurposeShape_Update`;");
            migrationBuilder.Sql("CREATE TRIGGER `TRG_Payments_PurposeShape_Update` BEFORE UPDATE ON `Payments` FOR EACH ROW BEGIN IF NOT ((NEW.`Purpose` = 0 AND NEW.`CompanyProfileId` IS NOT NULL AND NEW.`PlanId` IS NOT NULL AND NEW.`CandidateId` IS NULL AND NEW.`JobPostingId` IS NULL) OR (NEW.`Purpose` = 1 AND NEW.`CompanyProfileId` IS NOT NULL AND NEW.`CandidateId` IS NULL AND NEW.`PlanId` IS NULL) OR (NEW.`Purpose` = 2 AND NEW.`CandidateId` IS NOT NULL AND NEW.`PlanId` IS NOT NULL AND NEW.`CompanyProfileId` IS NULL AND NEW.`JobPostingId` IS NULL)) THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'CK_Payments_PurposeShape violated'; END IF; END");

            migrationBuilder.Sql("SET @ef_idx_exists = (SELECT COUNT(*) FROM information_schema.STATISTICS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'Notifications' AND INDEX_NAME = 'IX_Notifications_UserId_JobAlertJobKey');");
            migrationBuilder.Sql("SET @ef_stmt_sql = IF(@ef_idx_exists = 0, 'CREATE UNIQUE INDEX `IX_Notifications_UserId_JobAlertJobKey` ON `Notifications` (`UserId`, `JobAlertJobKey`)', 'SELECT 1');");
            migrationBuilder.Sql("PREPARE ef_stmt FROM @ef_stmt_sql;");
            migrationBuilder.Sql("EXECUTE ef_stmt;");
            migrationBuilder.Sql("DEALLOCATE PREPARE ef_stmt;");

                        migrationBuilder.Sql("SET @ef_obj_exists = (SELECT COUNT(*) FROM information_schema.TABLE_CONSTRAINTS WHERE CONSTRAINT_SCHEMA = DATABASE() AND TABLE_NAME = 'JobPostings' AND CONSTRAINT_NAME = 'CK_JobPostings_SalaryRange');");
            migrationBuilder.Sql("SET @ef_stmt_sql = IF(@ef_obj_exists = 0, 'ALTER TABLE `JobPostings` ADD CONSTRAINT `CK_JobPostings_SalaryRange` CHECK (SalaryMin IS NULL OR SalaryMax IS NULL OR SalaryMin <= SalaryMax)', 'SELECT 1');");
            migrationBuilder.Sql("PREPARE ef_stmt FROM @ef_stmt_sql;");
            migrationBuilder.Sql("EXECUTE ef_stmt;");
            migrationBuilder.Sql("DEALLOCATE PREPARE ef_stmt;");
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

            migrationBuilder.Sql("DROP TRIGGER IF EXISTS `TRG_Payments_PurposeShape_Insert`;");
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS `TRG_Payments_PurposeShape_Update`;");
            migrationBuilder.Sql("SET @ef_obj_exists = (SELECT COUNT(*) FROM information_schema.TABLE_CONSTRAINTS WHERE CONSTRAINT_SCHEMA = DATABASE() AND TABLE_NAME = 'Payments' AND CONSTRAINT_NAME = 'CK_Payments_PurposeShape');");
            migrationBuilder.Sql("SET @ef_stmt_sql = IF(@ef_obj_exists > 0, 'ALTER TABLE `Payments` DROP CHECK `CK_Payments_PurposeShape`', 'SELECT 1');");
            migrationBuilder.Sql("PREPARE ef_stmt FROM @ef_stmt_sql;");
            migrationBuilder.Sql("EXECUTE ef_stmt;");
            migrationBuilder.Sql("DEALLOCATE PREPARE ef_stmt;");

            migrationBuilder.Sql("SET @ef_idx_exists = (SELECT COUNT(*) FROM information_schema.STATISTICS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'Notifications' AND INDEX_NAME = 'IX_Notifications_UserId_JobAlertJobKey');");
            migrationBuilder.Sql("SET @ef_stmt_sql = IF(@ef_idx_exists > 0, 'DROP INDEX `IX_Notifications_UserId_JobAlertJobKey` ON `Notifications`', 'SELECT 1');");
            migrationBuilder.Sql("PREPARE ef_stmt FROM @ef_stmt_sql;");
            migrationBuilder.Sql("EXECUTE ef_stmt;");
            migrationBuilder.Sql("DEALLOCATE PREPARE ef_stmt;");

            migrationBuilder.DropCheckConstraint(
                name: "CK_JobPostings_SalaryRange",
                table: "JobPostings");

            migrationBuilder.DropColumn(
                name: "PrimaryCandidateId",
                table: "Resumes");

            migrationBuilder.Sql("SET @ef_obj_exists = (SELECT COUNT(*) FROM information_schema.TRIGGERS WHERE TRIGGER_SCHEMA = DATABASE() AND TRIGGER_NAME = 'TRG_Notifications_JobAlertJobKey_Insert');");
            migrationBuilder.Sql("SET @ef_stmt_sql = IF(@ef_obj_exists > 0, 'DROP TRIGGER `TRG_Notifications_JobAlertJobKey_Insert`', 'SELECT 1');");
            migrationBuilder.Sql("PREPARE ef_stmt FROM @ef_stmt_sql;");
            migrationBuilder.Sql("EXECUTE ef_stmt;");
            migrationBuilder.Sql("DEALLOCATE PREPARE ef_stmt;");

            migrationBuilder.Sql("SET @ef_obj_exists = (SELECT COUNT(*) FROM information_schema.TRIGGERS WHERE TRIGGER_SCHEMA = DATABASE() AND TRIGGER_NAME = 'TRG_Notifications_JobAlertJobKey_Update');");
            migrationBuilder.Sql("SET @ef_stmt_sql = IF(@ef_obj_exists > 0, 'DROP TRIGGER `TRG_Notifications_JobAlertJobKey_Update`', 'SELECT 1');");
            migrationBuilder.Sql("PREPARE ef_stmt FROM @ef_stmt_sql;");
            migrationBuilder.Sql("EXECUTE ef_stmt;");
            migrationBuilder.Sql("DEALLOCATE PREPARE ef_stmt;");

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

            migrationBuilder.Sql("SET @ef_idx_exists = (SELECT COUNT(*) FROM information_schema.STATISTICS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'Notifications' AND INDEX_NAME = 'IX_Notifications_UserId_Kind_RelatedJobPostingId');");
            migrationBuilder.Sql("SET @ef_stmt_sql = IF(@ef_idx_exists = 0, 'CREATE UNIQUE INDEX `IX_Notifications_UserId_Kind_RelatedJobPostingId` ON `Notifications` (`UserId`, `Kind`, `RelatedJobPostingId`)', 'SELECT 1');");
            migrationBuilder.Sql("PREPARE ef_stmt FROM @ef_stmt_sql;");
            migrationBuilder.Sql("EXECUTE ef_stmt;");
            migrationBuilder.Sql("DEALLOCATE PREPARE ef_stmt;");
        }
    }
}
