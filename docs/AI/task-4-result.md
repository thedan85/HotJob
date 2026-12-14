# Task 4 — Static root-cause of MySQL error 1295 during `MigrateAsync()`

Date: 2026-12-14 · Repo: `HotJob` · Project: `hotjob` (net10.0, EF Core + Pomelo MySQL)

Scope / method: **read-only static analysis only.** The app was not started, no database was
created/queried, no `.env*` file was read or printed, and no project file was changed.
The only file written is this report. Findings are traced from source + the official
MySQL 8.0 prepared-statement syntax list.

> **State note (verification time):** all line numbers and quoted SQL below refer to the
> **committed (`HEAD`) version** of `20261213170547_ConsolidatedAuditFixes.cs`, i.e. the buggy
> code that actually produced error 1295. While this read-only analysis was running, the working
> tree was changed by another process (not by this agent) to apply essentially the same fix
> proposed in §4: the `PREPARE` chains for the two Notifications triggers were replaced by direct
> `DROP TRIGGER IF EXISTS` + `CREATE TRIGGER` calls, and the `Down` path now uses direct
> `DROP TRIGGER IF EXISTS`. That uncommitted edit is **not** part of this deliverable and was not
> made or verified here; this report stays a diagnosis + proposed diff against `HEAD` only.

## Verdict (short)

`MigrateAsync()` (`hotjob/Program.cs:299`) fails in migration
**`20261213170547_ConsolidatedAuditFixes`**, not in the generated-column part and not in any
earlier migration.

The first failing statement on a freshly created database is the `PREPARE` at
**`hotjob/Migrations/20261213170547_ConsolidatedAuditFixes.cs:112`**, whose text comes from the
`SET @ef_stmt_sql = IF(..., 'CREATE TRIGGER ...', 'SELECT 1')` at **`:111`**.

```sql
-- :110  guard evaluates to 0 on a fresh DB (no trigger, plain non-generated column from :101)
SET @ef_obj_exists = (SELECT COUNT(*) FROM information_schema.TRIGGERS
                      WHERE TRIGGER_SCHEMA = DATABASE()
                        AND TRIGGER_NAME = 'TRG_Notifications_JobAlertJobKey_Insert')
                   + (SELECT COUNT(*) FROM information_schema.COLUMNS
                      WHERE TABLE_SCHEMA = DATABASE()
                        AND TABLE_NAME = 'Notifications'
                        AND COLUMN_NAME = 'JobAlertJobKey'
                        AND EXTRA LIKE '%GENERATED%');

-- :111  -> because @ef_obj_exists = 0, the variable becomes this string:
CREATE TRIGGER `TRG_Notifications_JobAlertJobKey_Insert` BEFORE INSERT ON `Notifications`
FOR EACH ROW SET NEW.`JobAlertJobKey` =
  CASE WHEN NEW.`Kind` = 'JobAlert' THEN NEW.`RelatedJobPostingId` ELSE NULL END

-- :112  the command EF actually sends; this is where the server raises 1295:
PREPARE ef_stmt FROM @ef_stmt_sql;
```

MySQL 8.0 does **not** allow `CREATE TRIGGER` as a prepared statement, so the server returns
`ER_UNSUPPORTED_PS` (1295, *"This command is not supported in the prepared statement protocol
yet"*) at the `PREPARE` step — before `EXECUTE` is ever reached.

Why the log did not name the SQL: the failing command's own text is only
`PREPARE ef_stmt FROM @ef_stmt_sql;` — the unsupported DDL lives in a user variable assigned by a
*previous* command. MySqlConnector surfaces the server error number/message only; EF Core logs
operation text at Debug level, so the log excerpt showed the generic `PREPARE` line rather than
the `CREATE TRIGGER` text.

The same bug is duplicated at **`:117`–`:118`** (the `..._Update` trigger), and in the `Down`
method for `DROP TRIGGER` at **`:209`–`:210`**, **`:215`–`:216`** (also not preparable).

---

## 1) Migration inventory (order = filename timestamp)

All 28 migrations, oldest → newest. Only four contain hand-written SQL; everything else is pure
EF Core operations and cannot produce error 1295.

| # | Migration | Hand-written SQL |
|---|-----------|------------------|
| 1 | `20260916135552_InitialCreate.cs` | no |
| 2 | `20260921085555_AddUniqueCompanyName.cs` | no |
| 3 | `20260921143951_AddRefreshTokens.cs` | no |
| 4 | `20260928062953_EmployerApplicant.cs` | no |
| 5 | `20260928082307_AdminSeeding.cs` | no |
| 6 | `20261003174845_CandidateProfilePrefs.cs` | no |
| 7 | `20261018151155_AddJobApprovalAndReviewSoftDelete.cs` | no |
| 8 | `20261026123644_AddPaymentCore.cs` | no |
| 9 | `20261027030924_AddModelTrainingLogIsActive.cs` | no |
| 10 | `20261027034226_AddJobAlertNotifications.cs` | no (added `IX_Notifications_UserId_Kind_RelatedJobPostingId`, later dropped at `ConsolidatedAuditFixes.cs:17`) |
| 11 | `20261027095035_AddCandidateIsDiscoverable.cs` | no |
| 12 | `20261102085548_RestrictSkillDeletes.cs` | no |
| 13 | `20261119055459_JobSkillMinYears.cs` | no |
| 14 | `20261123071649_AddAdminAuditLog.cs` | no |
| 15 | `20261123122108_AddApplicationSnapshotJson.cs` | no |
| 16 | `20261126033735_AddReviewReports.cs` | no |
| 17 | `20261126040837_AddJobPostingStatusExpiryIndex.cs` | no |
| 18 | `20261126153109_InterviewRounds.cs` | no |
| 19 | `20261126154245_AddJobModeration.cs` | no |
| 20 | `20261126154350_RestoreLegacyCompanyAndEmployerActivity.cs` | yes — plain `UPDATE`s, `:35` and `:43` |
| 21 | `20261126165636_BackfillCompanyEmployerIsActive.cs` | yes — plain `UPDATE`s, `:21` and `:23` |
| 22 | `20261129040933_AddPaymentRefund.cs` | no |
| 23 | `20261129135044_AddInterviewNotificationRevision.cs` | no |
| 24 | `20261129144953_AddNotificationBroadcasts.cs` | no |
| 25 | `20261206043031_AddCandidateJobAlertsEnabled.cs` | no |
| 26 | **`20261213170547_ConsolidatedAuditFixes.cs`** | **yes — ~50 `Sql()` calls: `PREPARE`/`EXECUTE`/`DEALLOCATE`, `SET @var`, triggers, indexes, generated column, checks, `UPDATE ... ROW_NUMBER()`** |
| 27 | `20261214024220_AddPaymentQuotaSnapshotAndManualGrantKey.cs` | yes — plain `UPDATE`, `:39` (`Down` only) |
| 28 | `20261214040905_AddApplicationInterviewCycle.cs` | no |

`ApplicationDbContextModelSnapshot.cs` and the `*.Designer.cs` files are metadata only and never
execute at runtime.

### Hand-written SQL detail

| File:line(s) | SQL | Prepared-statement safe on MySQL 8.0? |
|---|---|---|
| `20261126154350_...cs:35`, `:43` | `UPDATE ... SET IsActive = TRUE WHERE ...` | Yes (UPDATE); no PREPARE involved |
| `20261126165636_...cs:21`, `:23` | `UPDATE ... SET IsActive = 1 WHERE ...` | Yes |
| `20261214024220_...cs:39` | `UPDATE Payments SET Status = 1 WHERE Status = 6` | Yes |
| `ConsolidatedAuditFixes.cs:16–20` | `SET @ef_idx_exists = ...`; `SET @ef_stmt_sql = IF(...,'DROP INDEX ...','SELECT 1')`; `PREPARE`/`EXECUTE`/`DEALLOCATE` | Yes — `SET VARIABLE` and `DROP INDEX` are preparable |
| `ConsolidatedAuditFixes.cs:22–104` (13 blocks) | `SET @ef_obj_exists/@ef_stmt_sql = IF(...,'ALTER TABLE ... ADD COLUMN ...','SELECT 1')` + `PREPARE`/`EXECUTE`/`DEALLOCATE` | Yes — `ALTER TABLE` is preparable; includes the generated-column DDL at `:95` |
| **`ConsolidatedAuditFixes.cs:110–114`, `:116–120`** | `SET @ef_stmt_sql = IF(...,'CREATE TRIGGER ...','SELECT 1')` + `PREPARE`/`EXECUTE`/`DEALLOCATE` | **NO — `CREATE TRIGGER` is not preparable → 1295** |
| `ConsolidatedAuditFixes.cs:122–126` | `ALTER TABLE ... ADD CONSTRAINT ... CHECK` via PREPARE | Yes — `ALTER TABLE` |
| `ConsolidatedAuditFixes.cs:130–139` | `UPDATE Resumes ... JOIN (... ROW_NUMBER() OVER ...) ...` | Yes — `UPDATE`, window functions supported in 8.0 |
| `ConsolidatedAuditFixes.cs:141–145`, `:162–166`, `:168–172`, `:272–276` | `CREATE UNIQUE INDEX` / `ALTER TABLE ... ADD CONSTRAINT ... CHECK` via PREPARE | Yes — `CREATE INDEX`, `ALTER TABLE` |
| `ConsolidatedAuditFixes.cs:147–151` | `ALTER TABLE Payments ADD CONSTRAINT CK_Payments_PurposeShape CHECK (...)` via PREPARE | Yes on MySQL 8.0; MariaDB guard uses `VERSION() LIKE '%MariaDB%'` |
| `ConsolidatedAuditFixes.cs:156–160` | **`CREATE TRIGGER` sent directly** (`DROP TRIGGER IF EXISTS` first) | Yes — no PREPARE. The comment at `:154` explicitly says *"CREATE TRIGGER cannot go through PREPARE"* — proof the author knew the rule but did not apply it at `:111`/`:117` |
| `ConsolidatedAuditFixes.cs:186–198` (`Down`) | `DROP TRIGGER` direct; `ALTER TABLE ... DROP CHECK`, `DROP INDEX` via PREPARE | Yes for the direct DROPs and for `ALTER TABLE`/`DROP INDEX` |
| **`ConsolidatedAuditFixes.cs:208–218` (`Down`)** | `SET @ef_stmt_sql = IF(...,'DROP TRIGGER ...','SELECT 1')` + `PREPARE`/`EXECUTE`/`DEALLOCATE` | **NO — `DROP TRIGGER` is not preparable → 1295 on rollback** |

No `DELIMITER`, `LOCK TABLES`, `START TRANSACTION`/`COMMIT`, or stored `PROCEDURE`/`FUNCTION`/
`EVENT` creation appears in any migration. The semicolons inside the direct trigger bodies at
`:157`/`:160` are part of one `CREATE TRIGGER` compound statement, not multi-statement SQL, so
they are not a 1295 source.

---

## 2) Target server / version

| Evidence | Value |
|---|---|
| `hotjob/Program.cs:195` | `new MySqlServerVersion(new Version(8, 0, 36))` |
| `hotjob/Program.cs:196–197` | `UseMySql(connectionString, serverVersion)` — explicit, **no `AutoDetect`** |
| `hotjob/Data/DesignTimeDbContextFactory.cs:43` | same `MySqlServerVersion(8, 0, 36)` for design-time |
| `README.md` / `docs/phuong's doc/HUONG_DAN_CHAY_DU_AN.md:30` | "MySQL Server 8.0+" / install `mysql-server` |
| `docs/audits/qa-report-2026-12-12.md:13` | local **MySQL 8.0** (`hotjob` schema) |
| `project.sql:2` | EF Core + Pomelo MySQL, **MySQL 8.0** |
| docker-compose | none in repo (glob found no compose file) |

**Conclusion: the target is MySQL 8.0.36 (Pomelo/MySqlConnector), not MariaDB.** The migration's
`VERSION() LIKE '%MariaDB%'` checks and the "MariaDB forbids..." comments
(`ConsolidatedAuditFixes.cs:106`, `:152`) are defensive branches; the reported failure occurred
on MySQL 8.0, so those branches are not taken. (Note also that the explicit `MySqlServerVersion`
means Pomelo will not adapt DDL to an actual MariaDB even if one were used — the declared and
real servers must match.)

---

## 3) Ranked candidates

All rankings use the official MySQL 8.0 list of statements allowed as prepared statements:
`ALTER TABLE`, `ALTER USER`, `ANALYZE TABLE`, `CACHE INDEX`, `CALL`, `CHANGE MASTER`, `CHECKSUM`,
`COMMIT`, `CREATE/DROP INDEX`, `CREATE/RENAME/DROP DATABASE`, `CREATE/DROP TABLE`,
`CREATE/RENAME/DROP USER`, `CREATE/DROP VIEW`, `DELETE`, `DO`, `FLUSH`, `GRANT`, `INSERT`,
`INSTALL PLUGIN`, `KILL`, `LOAD INDEX INTO CACHE`, `OPTIMIZE TABLE`, `RENAME TABLE`, `REPAIR
TABLE`, `REPLACE`, `RESET`, `REVOKE`, `SELECT`, `SET`, `SHOW ...`, `TRUNCATE`, `UNINSTALL
PLUGIN`, `UPDATE`. **"Other statements are not supported."**
(<https://dev.mysql.com/doc/refman/8.0/en/sql-prepared-statements.html>)

### #1 — `CREATE TRIGGER` inside `PREPARE` (≈ certain; this is the crash)

- **`ConsolidatedAuditFixes.cs:111` string → `:112` failing `PREPARE`** (Insert trigger)
- **`ConsolidatedAuditFixes.cs:117` string → `:118` failing `PREPARE`** (Update trigger)

Why 1295 on MySQL 8.0.36: `CREATE TRIGGER` is absent from the preparable list; the server
rejects it at `PREPARE` time with `ER_UNSUPPORTED_PS` (1295). The guard at `:110`/`:116` is
guaranteed to evaluate to 0 on a fresh DB: no trigger exists yet, and the `JobAlertJobKey` column
was just added at `:101` as a **plain** `int NULL` (`EXTRA` empty, so `EXTRA LIKE '%GENERATED%'`
matches nothing). Therefore `@ef_stmt_sql` is set to the `CREATE TRIGGER` text, not to the
`'SELECT 1'` no-op. This is also the first statement in the file that is non-preparable, which
is why every earlier `PREPARE` chain succeeds and the log stops here.

Independent in-repo confirmation: the author uses the **working pattern** for the Payments
triggers at `:156–160` (direct `DROP TRIGGER IF EXISTS` + direct `CREATE TRIGGER`) and explains
at `:154–155`: *"CREATE TRIGGER cannot go through PREPARE, hence direct SQL with DROP IF EXISTS
for re-runs."* The Notifications triggers violate that same rule.

### #2 — `DROP TRIGGER` inside `PREPARE` in `Down` (certain, but not the reported failure)

- **`ConsolidatedAuditFixes.cs:209` → `:210`**, and **`:215` → `:216`**.

`DROP TRIGGER` is likewise not in the preparable list, so any rollback of this migration would
also die with 1295. It is ranked second only because `MigrateAsync()` on a fresh database runs
`Up`, not `Down`. Should be fixed together with #1.

### #3 — Generated-column DDL `PrimaryCandidateId` at `:95` → `PREPARE` at `:96` (unlikely)

`ALTER TABLE ... ADD COLUMN ... GENERATED ALWAYS AS (...) VIRTUAL` is an `ALTER TABLE`, which
**is** preparable on MySQL 8.0, and the column does not exist on a fresh DB, so the real DDL is
executed. It precedes the failing trigger block and succeeds. The MariaDB-specific restriction
(`Generated column ... can't ...` / 1901, noted at `:106` and in
`ApplicationDbContext.cs:81–82`) does not apply to the declared MySQL 8.0 server. Same for the
`CREATE UNIQUE INDEX` on the generated column at `:142–145` (`CREATE INDEX` is preparable).

### #4 — `SET @var` chains / `IF(...)` / user variables (not a cause)

`SET VARIABLE` is explicitly preparable and the variables are plain scalars/strings; they are
sent as separate commands over the same connection (EF migrations reuse one connection, so the
variables persist as intended). No 1295 here.

### #5 — Plain `UPDATE` migrations (not a cause)

`UPDATE` is preparable and these are sent directly anyway. They also run before the failing
migration and cannot account for a 1295.

---

## 4) Proposed fix for the top candidate — **diff only, NOT applied**

Replace the two PREPARE-wrapped `CREATE TRIGGER` blocks with direct SQL, exactly mirroring the
Payments triggers at `:156–160`. `DROP ... IF EXISTS` keeps the migration re-runnable, which
was the original intent of the existence guards.

```diff
--- a/hotjob/Migrations/20261213170547_ConsolidatedAuditFixes.cs
+++ b/hotjob/Migrations/20261213170547_ConsolidatedAuditFixes.cs
@@ -103,21 +103,17 @@
             migrationBuilder.Sql("SET @ef_stmt_sql = IF(@ef_obj_exists = 0, 'ALTER TABLE `Notifications` ADD COLUMN `JobAlertJobKey` int NULL', 'SELECT 1');");
             migrationBuilder.Sql("PREPARE ef_stmt FROM @ef_stmt_sql;");
             migrationBuilder.Sql("EXECUTE ef_stmt;");
             migrationBuilder.Sql("DEALLOCATE PREPARE ef_stmt;");
 
-            // MariaDB forbids GENERATED columns over FK columns (error 1901), so the
-            // key is maintained by triggers instead where the column is not generated.
-            // (FK SET NULL actions do not fire triggers; a stale key for a deleted job
-            // is harmless because job ids are never reused.)
-            migrationBuilder.Sql("SET @ef_obj_exists = (SELECT COUNT(*) FROM information_schema.TRIGGERS WHERE TRIGGER_SCHEMA = DATABASE() AND TRIGGER_NAME = 'TRG_Notifications_JobAlertJobKey_Insert' ) + (SELECT COUNT(*) FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'Notifications' AND COLUMN_NAME = 'JobAlertJobKey' AND EXTRA LIKE '%GENERATED%');");
-            migrationBuilder.Sql("SET @ef_stmt_sql = IF(@ef_obj_exists = 0, 'CREATE TRIGGER `TRG_Notifications_JobAlertJobKey_Insert` BEFORE INSERT ON `Notifications` FOR EACH ROW SET NEW.`JobAlertJobKey` = CASE WHEN NEW.`Kind` = ''JobAlert'' THEN NEW.`RelatedJobPostingId` ELSE NULL END', 'SELECT 1');");
-            migrationBuilder.Sql("PREPARE ef_stmt FROM @ef_stmt_sql;");
-            migrationBuilder.Sql("EXECUTE ef_stmt;");
-            migrationBuilder.Sql("DEALLOCATE PREPARE ef_stmt;");
-
-            migrationBuilder.Sql("SET @ef_obj_exists = (SELECT COUNT(*) FROM information_schema.TRIGGERS WHERE TRIGGER_SCHEMA = DATABASE() AND TRIGGER_NAME = 'TRG_Notifications_JobAlertJobKey_Update' ) + (SELECT COUNT(*) FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'Notifications' AND COLUMN_NAME = 'JobAlertJobKey' AND EXTRA LIKE '%GENERATED%');");
-            migrationBuilder.Sql("SET @ef_stmt_sql = IF(@ef_obj_exists = 0, 'CREATE TRIGGER `TRG_Notifications_JobAlertJobKey_Update` BEFORE UPDATE ON `Notifications` FOR EACH ROW SET NEW.`JobAlertJobKey` = CASE WHEN NEW.`Kind` = ''JobAlert'' THEN NEW.`RelatedJobPostingId` ELSE NULL END', 'SELECT 1');");
-            migrationBuilder.Sql("PREPARE ef_stmt FROM @ef_stmt_sql;");
-            migrationBuilder.Sql("EXECUTE ef_stmt;");
-            migrationBuilder.Sql("DEALLOCATE PREPARE ef_stmt;");
+            // MySQL 8.0 rejects CREATE TRIGGER via PREPARE (ER_UNSUPPORTED_PS / 1295).
+            // On the supported server JobAlertJobKey is a plain column (see :101), so
+            // these triggers are required, not optional. Create them directly, as the
+            // Payments triggers do below (:156-160); DROP IF EXISTS makes re-runs safe.
+            migrationBuilder.Sql("DROP TRIGGER IF EXISTS `TRG_Notifications_JobAlertJobKey_Insert`;");
+            migrationBuilder.Sql("CREATE TRIGGER `TRG_Notifications_JobAlertJobKey_Insert` BEFORE INSERT ON `Notifications` FOR EACH ROW SET NEW.`JobAlertJobKey` = CASE WHEN NEW.`Kind` = 'JobAlert' THEN NEW.`RelatedJobPostingId` ELSE NULL END");
+            migrationBuilder.Sql("DROP TRIGGER IF EXISTS `TRG_Notifications_JobAlertJobKey_Update`;");
+            migrationBuilder.Sql("CREATE TRIGGER `TRG_Notifications_JobAlertJobKey_Update` BEFORE UPDATE ON `Notifications` FOR EACH ROW SET NEW.`JobAlertJobKey` = CASE WHEN NEW.`Kind` = 'JobAlert' THEN NEW.`RelatedJobPostingId` ELSE NULL END");
 
             // Legacy rows may hold several primary resumes per candidate; keep the
```

Also fix the rollback path (same root cause):

```diff
--- a/hotjob/Migrations/20261213170547_ConsolidatedAuditFixes.cs
+++ b/hotjob/Migrations/20261213170547_ConsolidatedAuditFixes.cs
@@ -205,14 +205,8 @@
             migrationBuilder.DropColumn(
                 name: "PrimaryCandidateId",
                 table: "Resumes");
 
-            migrationBuilder.Sql("SET @ef_obj_exists = (SELECT COUNT(*) FROM information_schema.TRIGGERS WHERE TRIGGER_SCHEMA = DATABASE() AND TRIGGER_NAME = 'TRG_Notifications_JobAlertJobKey_Insert');");
-            migrationBuilder.Sql("SET @ef_stmt_sql = IF(@ef_obj_exists > 0, 'DROP TRIGGER `TRG_Notifications_JobAlertJobKey_Insert`', 'SELECT 1');");
-            migrationBuilder.Sql("PREPARE ef_stmt FROM @ef_stmt_sql;");
-            migrationBuilder.Sql("EXECUTE ef_stmt;");
-            migrationBuilder.Sql("DEALLOCATE PREPARE ef_stmt;");
-
-            migrationBuilder.Sql("SET @ef_obj_exists = (SELECT COUNT(*) FROM information_schema.TRIGGERS WHERE TRIGGER_SCHEMA = DATABASE() AND TRIGGER_NAME = 'TRG_Notifications_JobAlertJobKey_Update');");
-            migrationBuilder.Sql("SET @ef_stmt_sql = IF(@ef_obj_exists > 0, 'DROP TRIGGER `TRG_Notifications_JobAlertJobKey_Update`', 'SELECT 1');");
-            migrationBuilder.Sql("PREPARE ef_stmt FROM @ef_stmt_sql;");
-            migrationBuilder.Sql("EXECUTE ef_stmt;");
-            migrationBuilder.Sql("DEALLOCATE PREPARE ef_stmt;");
+            // DROP TRIGGER is not preparable either; issue it directly (idempotent).
+            migrationBuilder.Sql("DROP TRIGGER IF EXISTS `TRG_Notifications_JobAlertJobKey_Insert`;");
+            migrationBuilder.Sql("DROP TRIGGER IF EXISTS `TRG_Notifications_JobAlertJobKey_Update`;");
 
             migrationBuilder.DropColumn(
                 name: "JobAlertJobKey",
                 table: "Notifications");
```

Notes on the fix:

- The `@ef_obj_exists` / `@ef_stmt_sql` guard cannot be kept in SQL: there is no server-side way
  to conditionally run DDL without `PREPARE` (and `DELIMITER` is a mysql-client directive, not a
  server statement, so it cannot be used from `MigrationBuilder.Sql`). On the declared MySQL
  8.0.36 target the guard is always false anyway, because the column is added as plain at `:101`.
- If support for a drifted MariaDB database with a *generated* `JobAlertJobKey` must be retained,
  decide MySQL-vs-MariaDB in C# (server-version/provider check) and emit the triggers only for
  the plain-column branch — do not reintroduce `PREPARE`/`CREATE TRIGGER`.
- After the fix, the next statements to watch are `:156–160`: they already avoid `PREPARE`, but
  they execute compound trigger bodies via one `Sql()` call. That is a single `CREATE TRIGGER`
  statement, so it is safe; if a client ever splits on `;`, use a single `CREATE TRIGGER` per
  call as shown.
- Do **not** edit `*.Designer.cs` / `ApplicationDbContextModelSnapshot.cs`; the snapshot already
  reflects the model. The drift is that the model declares `JobAlertJobKey` as a computed column
  (`ApplicationDbContext.cs:168–175`, snapshot `:782`) while `Up()` at `:101` creates it plain and
  maintains it with triggers. That mismatch is a separate consistency issue, not the 1295 cause.

---

## 5) Is the generated-column migration (`PrimaryCandidateId` on `Resumes`) involved?

**No — not as the cause.** The generated column lives inside the *same* migration
(`20261213170547_ConsolidatedAuditFixes`), not in a separate one:

- `:94–98` — `ALTER TABLE Resumes ADD COLUMN PrimaryCandidateId int GENERATED ALWAYS AS (...) VIRTUAL`, wrapped in `PREPARE`/`EXECUTE`/`DEALLOCATE`.
- `:128–139` — backfill `UPDATE ... ROW_NUMBER()` demoting duplicate primaries.
- `:141–145` — `CREATE UNIQUE INDEX IX_Resumes_PrimaryCandidateId` via `PREPARE`.
- `:183–184`, `:204–206` — `Down` drops the index/column.

`ALTER TABLE` and `CREATE INDEX` are both preparable on MySQL 8.0.36, so these execute
successfully *before* the failing trigger block. `ApplicationDbContext.cs:79–88` confirms the
intent: a virtual generated column is used because MySQL lacks partial indexes. The original
pre-rewrite migration used EF's `AddColumn(..., computedColumnSql: ..., stored: false)`; commit
`3e2d447` ("tolerate drifted schema in consolidated migration") replaced those EF operations
with the `SET @var` + `PREPARE` chains and introduced the plain-column-plus-triggers approach —
that rewrite is what introduced error 1295.

---

## Other suspicious migrations (defensive notes)

- `20261214024220_AddPaymentQuotaSnapshotAndManualGrantKey.cs:39` — `UPDATE Payments SET
  Status = 1 WHERE Status = 6` runs in `Down` only; harmless.
- `20261126154350_...:35–50` and `20261126165636_...:21–24` — plain `UPDATE`s; harmless.
- `ConsolidatedAuditFixes.cs:147–160` — the `CK_Payments_PurposeShape` check is guarded by
  `VERSION() LIKE '%MariaDB%'`; on MySQL it adds the CHECK and then *also* creates the two
  triggers unconditionally. Not a 1295 source, but worth noting that the CHECK and triggers are
  intentional duplicates on MySQL (comment at `:152–155`).
- `ConsolidatedAuditFixes.cs:147` and `:110`/`:116` use `information_schema` reads with
  `EXTRA LIKE '%GENERATED%'`; on MySQL 8.0 a plain column has empty `EXTRA`, so the trigger
  branches are always taken on a fresh DB — this is what makes #1 deterministic rather than
  intermittent.
