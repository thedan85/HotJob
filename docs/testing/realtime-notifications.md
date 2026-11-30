# Realtime notifications verification record

Date: 2026-11-30 (verification run, post-task UI/UX refinement, then final review fixes). Base commit: `8215789313c55a6e9acc28bc160d72a95225fac0`; refinement base `fa3e7405b24166268b7110e41a3aa2d7b2564e75`; final reviewed code `2f0e179f1aab65a3f83541447dfb93d15bedfa03`.

Verdict (2026-11-30): **local build, full suite, additive migration script, approved
isolated MySQL preservation/races, and actual single-process production startup with real JWT
API checks all have passing evidence. Browser checks against the production app cover public
pages. The earlier build-output host lacked published static web assets (HTTP 500 for
Blazor/reconnect JS), which was the real cause of the failed login flow; a local published
app on the same target-only environment served those assets 200, and authenticated
candidate/admin browser acceptance then passed. Bounded published-app offline plus forced-socket reconnect repair has controller evidence;
real network outage/backoff limits remain unverified. Recognized in-flight MySQL
contention is now classified as same-key Conflict and strictly verified by fix `30e5834`;
the defect result at reviewed code `2f0e179` was initial pre-fix evidence, superseded by
that fix. Named bounded role/state/producer browser/API checks are closed in section 12; they supersede the older partial statements below. Remaining unwaived gaps: physical real-network recovery/backoff and the API-versus-button / durable-screenshot limits recorded in section 12.** Historical verdict: the earlier
MySQL/production gates were NOT RUN before the approved continuation; this record preserves
those historical results in sections 3 and 9. No migration touched the original database.
Section 10 records the continuation; section 8 records the UI refinement.

## 1. What ran and what did not

| Gate | Status | Evidence |
| --- | --- | --- |
| Release build of `hotjob/hotjob.csproj` | RUN, exit 0 | 0 errors, 2 pre-existing `NU1902` warnings (MySqlConnector 2.4.0) |
| Full `hotjob.Tests` suite | RUN, exit 0 | 1282 originally; 1284 after UI refinement (section 8); historical controller run on final reviewed code `2f0e179`: 1288 passed, zero failed/skipped (section 9); latest fix `30e5834` and controller fresh restored-source run: 1292 passed, zero failed/skipped (section 11) |
| Additive migration script regeneration | RUN, exit 0 | Full SQL in section 4; generated with `DesignTimeDbContextFactory` and a dummy loopback connection string, no database connection |
| `git diff --check` | RUN, exit 0 | no whitespace errors |
| Disposable wrapper browser checks | RUN (post-refinement acceptance) | section 5 (original smoke) and section 8 (fixed 320/768/1024/1440, a11y, console, bounded reconnect). Real product/components, synthetic identities, isolated SQLite, loopback only |
| MySQL migration preservation / legacy fixture | RUN (2026-11-30 continuation) | approved isolated `hotjob_notification_verify`; exact fixture preservation, `Revision=0`, nullable/duplicate/cascade/FK checks; section 10. Historical: NOT RUN before continuation (section 3) |
| Real MySQL two-connection races / recipient-delete rollback | RUN (2026-11-30 continuation) | seven harness race modes (five separate-connection barriers, in-flight/replay and recipient-delete rollback); section 10. Historical: NOT RUN before continuation (section 3) |
| Approved disposable production app startup (`NotificationVerification`) | RUN (2026-11-30 continuation) | one target-only `dotnet run --no-launch-profile` process, synthetic JWT/Seed env, migrations/seeding on target only; real JWT/API checks passed; section 10. Historical: NOT RUN before continuation (section 3) |
| Browser disconnect/reconnect | BOUNDED RUN (published app) + wrapper observation | controller: established WebSocket, offline plus `_internal.forceCloseConnection()` produced "Connection disconnected", one forced DB row invisible while offline, new socket and correct count 4,558 ms after restore (section 10). Wrapper-only 5.1 s observation in sections 5.7/8. Real network/backoff NOT VERIFIED |
| Real JWT / API against production Program | RUN (2026-11-30 continuation) | admin/candidate login 200, unauthenticated and invalid Bearer 401, personal inbox and unread-count 200, admin broadcast 200 with same-key replay; section 10 |
| Browser against production Program | RUN for covered surfaces (2026-11-30 published-app correction) | static-asset 500 root cause proven; published local app served assets 200; real login, two-tab convergence, admin UI broadcast, UTC/encoding/focus, 0 console errors before offline emulation with expected offline resource errors during the bounded reconnect (section 10). Named bounded role/state/producer checks closed in section 12; real-network/backoff still unverified |

Dependency advisories are unchanged and not waived: `NU1902` MySqlConnector 2.4.0 (moderate), `NU1903` SQLitePCLRaw.lib.e_sqlite3 2.1.10 (high). This feature neither fixes nor suppresses them.

## 2. Exact commands and results

Run from the worktree root in PowerShell. Logs are in the ignored
`.superpowers/sdd/2026-11-28-realtime-notifications/browser-host/verify-logs/` directory.

```powershell
dotnet build hotjob/hotjob.csproj --configuration Release
# Build succeeded. 0 Error(s), 2 Warning(s) (NU1902). Exit 0.

dotnet test hotjob/Tests/hotjob.Tests/hotjob.Tests.csproj --configuration Release
# Original run: Passed! - Failed: 0, Passed: 1282, Skipped: 0, Total: 1282, Duration: 1 m 10 s. Exit 0.
# Post-refinement: Passed! - Failed: 0, Passed: 1284, Skipped: 0, Total: 1284, Duration: 1 m 16 s. Exit 0.
# Restore also reported pre-existing NU1903 for SQLitePCLRaw.lib.e_sqlite3 2.1.10.

$previousConnection = $env:ConnectionStrings__DefaultConnection
$env:ConnectionStrings__DefaultConnection = "Server=127.0.0.1;Port=3306;Database=hotjob_notification_script_only;User=dummy;Password=dummy;"
dotnet ef migrations script 20261126154350_RestoreLegacyCompanyAndEmployerActivity AddNotificationBroadcasts --project hotjob/hotjob.csproj --startup-project hotjob/hotjob.csproj
if ($null -eq $previousConnection) { Remove-Item Env:ConnectionStrings__DefaultConnection } else { $env:ConnectionStrings__DefaultConnection = $previousConnection }
# Build succeeded, full script emitted (section 4). Exit 0. No connection attempted.
# The pre-existing value, if any, is restored rather than discarded.

git diff --check
# no output. Exit 0.
```

Assembly hashes (SHA256), matched between product build, test output and wrapper output before browser work:

```
product hotjob.dll        D5C0A740C9874C97BE3BBEA5F9F0363E1530C371C845D529339E7D2698A4C43E
test hotjob.dll           D5C0A740C9874C97BE3BBEA5F9F0363E1530C371C845D529339E7D2698A4C43E
wrapper hotjob.dll        D5C0A740C9874C97BE3BBEA5F9F0363E1530C371C845D529339E7D2698A4C43E
test hotjob.Tests.dll     558DE2D62ECFBECB540548EEDE5B17DD708A98BE65702B997EFBB12F0C8B3535
wrapper hotjob.Tests.dll  558DE2D62ECFBECB540548EEDE5B17DD708A98BE65702B997EFBB12F0C8B3535
```

Post-refinement hashes, again matched product/wrapper before all browser assertions (the final CSS-only change did not alter either DLL hash):

```
hotjob.dll       71765B914F5A67EE25024ACCE8A17E1AD038E6EDEF493FA0BBD865EED37A203B
hotjob.Tests.dll 2D05F9CD61193EB16E3A67936B80FAA52554374BD9581E448CBEB19978ACB6FD
```

## 3. MySQL and production gates: NOT RUN

Preflight evidence (ignored log `environment-gates.log`):

```
docker version  -> failed to connect to the docker API at npipe:////./pipe/dockerDesktopLinuxEngine
mysql on PATH               : False
mysqld on PATH              : False
HOTJOB_NOTIFICATION_TEST_CONNECTION present : False
Docker daemon was not started, no packages were installed, no secrets were read.
```

No connection string was used, printed or invented. No environment was switched to
`NotificationVerification`; no `dotnet run` of the product project was attempted.
No migration was applied anywhere. Therefore the following remain **blocked**:

- Step 2 preservation of legacy rows, interviews acquiring `Revision = 0`, nullable
  broadcast keys, duplicate-key and cascade/restrict behaviour on real MySQL.
- Step 3 two-connection races (ATS close, owner/admin membership, identical interview
  edits, same broadcast key) and the second-connection recipient-delete rollback.
- Step 4 production JWT validation, real MySQL fan-out and production startup/seeding.

### Required procedure when an approved disposable database exists

These steps are **not executed in this task**. Their order is mandatory: a new empty
database must be migrated to the old baseline before the fixture can be inserted.

1. **Validate.** Require a **new, empty, explicitly approved** database. Verify
   `HOTJOB_NOTIFICATION_TEST_CONNECTION` is nonempty and still identifies that database
   without printing its value. Never use the default or an unknown database; never
   downgrade a populated one. Record the pre-migration state.
2. **Migrate to the old baseline** on that empty database (PowerShell only):

```powershell
dotnet ef database update 20261126154350_RestoreLegacyCompanyAndEmployerActivity --project hotjob/hotjob.csproj --startup-project hotjob/hotjob.csproj --connection "$env:HOTJOB_NOTIFICATION_TEST_CONNECTION"
```

3. **Seed and capture old values in one SQL session.** Keep this session open for its
   session variables. Stop on any error; roll back rather than continuing after a failed
   insert. The fixture supplies the Identity/profile/job/application foreign-key
   prerequisites; the SQLite `TestFixture` cannot seed MySQL. Record the two non-personal
   result sets exactly as "before" values.

```sql
START TRANSACTION;
SET @verify_user = CONCAT('notification-verify-', REPLACE(UUID(), '-', ''));
SET @verify_stamp = '2026-11-28 09:30:00.000000';
INSERT INTO AspNetUsers
    (Id, CreatedAt, IsActive, UserName, NormalizedUserName,
     EmailConfirmed, PhoneNumberConfirmed, TwoFactorEnabled, LockoutEnabled, AccessFailedCount)
VALUES (@verify_user, @verify_stamp, TRUE, @verify_user, UPPER(@verify_user),
        FALSE, FALSE, FALSE, FALSE, 0);
INSERT INTO Candidates (UserId, FullName, IsDiscoverable)
VALUES (@verify_user, 'Notification verification fixture', FALSE);
SET @verify_candidate = LAST_INSERT_ID();
INSERT INTO Resumes (CandidateId, Title, IsPrimary, CreatedAt)
VALUES (@verify_candidate, 'Verification resume', TRUE, @verify_stamp);
SET @verify_resume = LAST_INSERT_ID();
INSERT INTO CompanyProfiles (CompanyName, Status, IsActive)
VALUES (CONCAT('Verification company ', @verify_user), 1, TRUE);
SET @verify_company = LAST_INSERT_ID();
INSERT INTO JobPostings
    (CompanyProfileId, Title, Description, ExperienceRequired, JobType, Status, CreatedAt)
VALUES (@verify_company, 'Verification job', 'Fixture only', 0, 0, 1, @verify_stamp);
SET @verify_job = LAST_INSERT_ID();
INSERT INTO Applications
    (JobPostingId, ResumeId, CandidateId, CurrentStatus, AppliedAt)
VALUES (@verify_job, @verify_resume, @verify_candidate, 3, @verify_stamp);
SET @verify_application = LAST_INSERT_ID();
INSERT INTO Interviews
    (ApplicationId, Round, InterviewDate, LocationOrLink, InterviewType, Notes, Status)
VALUES (@verify_application, 2, '2026-12-01 10:30:00.000000',
        'Verification room', 0, 'Fixture only', 0);
SET @verify_interview = LAST_INSERT_ID();
INSERT INTO Notifications
    (UserId, Title, Content, Kind, RelatedJobPostingId, IsRead, CreatedAt)
VALUES
    (@verify_user, 'Legacy unread', 'Fixture only', NULL, NULL, FALSE, @verify_stamp),
    (@verify_user, 'Legacy read', 'Fixture only', NULL, NULL, TRUE, @verify_stamp),
    (@verify_user, 'Legacy alert', 'Fixture only', 'JobAlert', @verify_job, FALSE, @verify_stamp);
COMMIT;
SELECT Id, Title, Content, Kind, RelatedJobPostingId, IsRead, CreatedAt
FROM Notifications WHERE UserId = @verify_user ORDER BY Id;
SELECT Id, ApplicationId, Round, InterviewDate, LocationOrLink, InterviewType, Notes, Status
FROM Interviews WHERE Id = @verify_interview;
```

4. **Apply the new migrations** in the terminal (PowerShell only). Do not run SQL here:

```powershell
dotnet ef database update AddNotificationBroadcasts --project hotjob/hotjob.csproj --startup-project hotjob/hotjob.csproj --connection "$env:HOTJOB_NOTIFICATION_TEST_CONNECTION"
```

5. **Compare in the same SQL session as step 3.** Re-run both SELECTs, compare every
   recorded value, then check the interview revision. All statements below are SQL, not
   PowerShell; `@verify_user` and `@verify_interview` still exist in the open session.

```sql
SELECT Id, Title, Content, Kind, RelatedJobPostingId, IsRead, CreatedAt
FROM Notifications WHERE UserId = @verify_user ORDER BY Id;
SELECT Id, ApplicationId, Round, InterviewDate, LocationOrLink, InterviewType, Notes, Status
FROM Interviews WHERE Id = @verify_interview;
SELECT Revision FROM Interviews WHERE Id = @verify_interview;
```

Require `Revision = 0` and an exact value-for-value match with the step 3 outputs.
Assert legacy IDs/values/read flags survive, nullable broadcast keys coexist, duplicate
non-null broadcast copies fail, and JobAlert uniqueness plus user-delete cascade and
restrictive broadcast FK behave as specified. Use **additional** fixture rows in this
disposable database for constraint/destructive assertions; do not delete the preservation
fixture or real data.

6. **Races.** Run the two-connection cases (ATS close, owner/admin membership, identical
   interview edits, same broadcast key) and the second-connection recipient-delete
   rollback. A deadlock/lock-timeout may abort an attempt; never label an aborted attempt
   a successful replay. Retry with the original broadcast key when applicable.

## 4. Regenerated additive migration script

Generated with `DesignTimeDbContextFactory` and the dummy loopback connection above; the
entire script is reproduced here for review (no database was contacted):

```sql
START TRANSACTION;
ALTER TABLE `Interviews` ADD `Revision` bigint NOT NULL DEFAULT 0;

INSERT INTO `__EFMigrationsHistory` (`MigrationId`, `ProductVersion`)
VALUES ('20261129135044_AddInterviewNotificationRevision', '9.0.0');

ALTER TABLE `Notifications` ADD `BroadcastId` int NULL;

CREATE TABLE `NotificationBroadcasts` (
    `Id` int NOT NULL AUTO_INCREMENT,
    `AdminUserId` varchar(255) CHARACTER SET utf8mb4 NOT NULL,
    `RequestId` char(36) COLLATE ascii_general_ci NOT NULL,
    `Audience` varchar(20) CHARACTER SET utf8mb4 NOT NULL,
    `Title` varchar(200) CHARACTER SET utf8mb4 NOT NULL,
    `Content` varchar(2000) CHARACTER SET utf8mb4 NOT NULL,
    `RecipientCount` int NOT NULL,
    `CreatedAt` datetime(6) NOT NULL,
    CONSTRAINT `PK_NotificationBroadcasts` PRIMARY KEY (`Id`)
) CHARACTER SET=utf8mb4;

CREATE INDEX `IX_Notifications_BroadcastId` ON `Notifications` (`BroadcastId`);

CREATE UNIQUE INDEX `IX_Notifications_UserId_BroadcastId` ON `Notifications` (`UserId`, `BroadcastId`);

CREATE INDEX `IX_Notifications_UserId_CreatedAt_Id` ON `Notifications` (`UserId`, `CreatedAt`, `Id`);

CREATE UNIQUE INDEX `IX_NotificationBroadcasts_AdminUserId_RequestId` ON `NotificationBroadcasts` (`AdminUserId`, `RequestId`);

ALTER TABLE `Notifications` ADD CONSTRAINT `FK_Notifications_NotificationBroadcasts_BroadcastId` FOREIGN KEY (`BroadcastId`) REFERENCES `NotificationBroadcasts` (`Id`) ON DELETE RESTRICT;

INSERT INTO `__EFMigrationsHistory` (`MigrationId`, `ProductVersion`)
VALUES ('20261129144953_AddNotificationBroadcasts', '9.0.0');

COMMIT;
```

## 5. Disposable-wrapper browser evidence

The wrapper is an ignored, disposable host under
`.superpowers/sdd/2026-11-28-realtime-notifications/browser-host/`. It references the
**real product** `App`, Razor components, `NotificationInboxService`, `NotificationFeed`,
`NotificationCircuitState`, `NotificationBroadcaster`, `NotificationRealtime`,
`AdminBroadcastService`, `AdminAuditService` and `HotJobAuthStateProvider`. It never runs
production `Program.cs`. Data uses an isolated SQLite file in the temp folder
(`opencode-task15-notify-shared.db`), shared-cache, loopback-only, ephemeral data protection,
randomized antiforgery cookie, warning-level logging. Synthetic users: `cand`, `emp`, `dual`,
`admin`, `pending`, `rejected`, `disabled`. Each wrapper process has one synthetic identity
from `--identity`; identity is **not** real authentication. Fault modes are deterministic
harness injection, not proof of production timing or transport failures.

### 5.1 Candidate inbox, ordering, UTC, encoding, event kinds

- `GET /notifications` 200, title `Notifications | HotJob`, summary `8 unread of 9 · page 1 of 1`.
- One navbar inbox link: `a.nav-link-notifications`, href `notifications`, text `Notifications 8`, badge `8`. No duplicate link; footer links are separate and were not counted.
- All nine seeded rows rendered in `CreatedAt` descending order. Kinds visible: `ApplicationSubmitted`, `ApplicationStatusChanged`, `InterviewScheduled`, `InterviewUpdated`, `InterviewCancelled`, `EmployerMessage`, `CompanyApproved`, `MembershipApproved`, and a legacy null `Kind`.
- Interview detail row text: `Round 2: interview for "Verification job" updated to 2026-12-01 10:30 UTC. Status: Scheduled. Type: Onsite. Notes: Bring portfolio. Location: Verification room 42.` This is injected notification content, not the MyApplications page.
- Machine time: `<time datetime="2026-11-28T09:38:00.0000000Z">28 Nov 2026, 09:38 UTC</time>`.
- Encoded payload: `.notification-content` innerHTML was `Plain &lt;b&gt;tag&lt;/b&gt; stays text in the inbox.` — no `<b>` element produced.
- Reading the rendered page did not change persisted state: the pre-render `/__test/state` showed 39 rows / 38 unread, matching the seed plus one pre-read row; only an explicit UI click changed it.

### 5.2 Mark-read and two-tab convergence

- Two owned tabs on the same candidate identity both showed `8 unread of 9 · page 1 of 1`.
- Real UI click on `Mark read` for `Membership approved` in tab A. `wait_for` text `7 unread of 9` succeeded in both tabs (2 ms and 5 ms). Both badges became `7`; both showed 7 `Mark read` buttons; neither URL changed; no manual reload.

### 5.3 Live signal, dropped-hint recovery

- Real `INotificationBroadcaster` path: `POST /__test/notify?user=cand&title=LiveSignalProbe` (signal=true) appeared in both tabs in ~5 ms; count went `7 unread of 9` → `8 unread of 10`.
- Dropped post-commit hint: `POST /__test/notify?user=cand&title=DroppedHintProbe&signal=false` inserted a row without publishing. Before: badge `8`, no probe text. `wait_for` text `DroppedHintProbe` succeeded after 9.3 s via the real 30-second reconciliation timer; after: badge `9`, `9 unread of 11`, probe first. This is a deterministic wrapper omission of the signal, not a production transport failure.

### 5.4 Keyboard focus under background refresh

Real `Tab` press focused the `Mark read` button of `Company approved`. A live signal was then injected. `wait_for` title `FocusPreservationProbe` succeeded; URL unchanged; `document.activeElement` remained the same `Mark read` button on the same notification title while its row index shifted.

### 5.5 Admin composer (real `AdminBroadcastService`)

- Draft rendered with `#ab-audience`, `#ab-title` (`maxlength="200"`), `#ab-content` (`maxlength="2000"`).
- Empty submit produced `The Title field is required.` and `The Content field is required.`; phase stayed `Message details`.
- Filled `Admin <b>bold</b> title` / `Body <script>alert(1)</script> stays text`, audience `All`. Review moved to `Confirm broadcast`; the confirmation `<dd>` innerHTML was escaped (`Admin &lt;b&gt;bold&lt;/b&gt; title`, `Body &lt;script&gt;...`).
- Harness fault `unknown` (real send committed, wrapper reported failure) produced `Delivery result unknown`, `Retry same broadcast`, `Start a new broadcast`. Server `/__test/state` then showed `broadcasts: 1`, `notifications: 49` (six active recipients; the disabled synthetic user was excluded).
- Fault reset to `none`; `Retry same broadcast` (same `RequestId`) produced `Broadcast sent` / `6 recipients notified.` and state stayed `broadcasts: 1`, `notifications: 49` — original result replayed with no duplicate fan-out. The server log showed the expected SQLite unique-key collision on the duplicate claim, handled by the service's replay path.
- `Send another broadcast` showed the warned new-intent dialog and disabled the send button. `Yes, start a new broadcast` returned to an empty draft.
- Harness fault `slow` (2 s delay) showed button label `Sending…` with `disabled: true`; after 1.9 s `Broadcast sent` appeared. State then `broadcasts: 2`, `notifications: 55`, proving the busy lock prevented a duplicate second send.
- Admin console: one `info` entry (WebSocket connected), zero errors/warnings. The earlier `/api/auth/me` 404 was a harness endpoint omission, fixed by mapping that endpoint; it is not a product finding.

### 5.6 Role-neutral personal inbox and audiences

- `dual` identity: one navbar inbox link (`Notifications 3`), both Candidate and Employer menus, inbox titles `Second broadcast`, `Admin <b>bold</b> title`, `Dual-role notice` — one copy per broadcast, no duplicate dual-role message.
- `pending` identity: inbox accessible, `3 unread of 3`, one notifications link, received both broadcasts.
- `rejected` identity: inbox accessible, `2 unread of 2`, received both broadcasts. Role-based broadcast eligibility confirmed; the empty-inbox state was not rendered because this user received broadcasts.
- `disabled` identity was seeded but its inbox was not opened in the browser.

### 5.7 Responsive, console, and explicit omissions

- Viewports 320/768/1024/1440 measured. Toggle visible and `#site-menu` hidden at 320/768/1024; at 1440 menu visible without toggle, link rect `x=403,y=14,w=140,h=44`.
- **Reproduced 320 px defect (now fixed in section 8):** at 320, `document.documentElement.scrollWidth` exceeded `innerWidth` because long unbreakable notification titles and the `Mark read` button forced the implicit `.workspace` grid track wider than the 288 px shell. Screenshot of the original state: `C:/Users/phat/AppData/Local/Temp/opencode/postui-before-320.png`. Task 4 saw no overflow with shorter seed content; this was content-driven intrinsic sizing, not a global navbar/layout issue.
- Console on the candidate tab after the harness fix: `info` entries for `_blazor` normalization and WebSocket connected; zero `error`, zero `warning`, zero uncaught exceptions.
- **Correction to the earlier observation:** `browse.eval` defaults to an isolated world, which cannot see the page's own JS globals. Reading the live page with `world="main"` shows `typeof window.Blazor === "object"`, `Object.keys(window)` includes `Blazor`, and public keys include `disconnect`, `reconnect`, `pauseCircuit`, `resumeCircuit` plus `_internal.forceCloseConnection`. The earlier "window.Blazor is undefined" statement was an artifact of the isolated world, not a product fact. `Blazor.disconnect()` only sends a disconnect beacon and is not proof of transport recovery. Section 8 records the bounded socket-cycle observation.
- **Not exercised in browser:** production JWT validation, MySQL behaviour, MyApplications interview page UTC label, 10,000-recipient boundary, sign-out clearing, disabled-account sign-out, transient DB failure/retry, 10,001-recipient rejection, empty-inbox state.

## 6. Acceptance group traceability (spec section 11)

| Group | Evidence |
| --- | --- |
| 1 Inbox ownership/compatibility | Suite: `NotificationInboxTests.List_UsesUserOwnershipNotProfiles`, `AllOperations_RejectDisabledOrMissingUser`, `MarkAll_LaterInsertRemainsUnread`, `InboxOperations_UseFreshDisposedScopes`; `NotificationBroadcastModelTests.LegacyAlertUniquenessAndUserCascade_ArePreserved`; browser: candidate nine-row list, legacy null `Kind`, encoded payload, role-neutral single link. |
| 2 Recruitment producers | Suite: `RecruitmentNotificationTests.Apply_NotifiesDistinctEligibleCompanyEmployers`, `DuplicateApply_DoesNotCreateMoreNotifications`, `Rollback_WritesNoNotificationAndDoesNotSignal`; `ApplicationStatusNotificationTests.EveryAllowedStatusTransition_NotifiesOnce`, `CloseJob_RejectsOnlyOpenApplicationsAtomically`. Section 12: status via real JWT API with candidate browser receipt; application submit via UI. No employer Blazor button run. |
| 3 Interview/manual messages | Suite: `InterviewNotificationTests.Schedule_ContainsDetailsAndAutoAdvancesWithOneNotification`, `RealUpdate_AdvancesRevisionAndNotifiesOnce`, `ConcurrentSameRevision_HasOneWinner`, `MaximumInterviewFields_AreStoredFullyWithBoundedNotification`; `NotificationTextTests.Interview_ContainsRequiredDetailsInUtc`; browser: full interview detail text and UTC `datetime` in the candidate inbox. |
| 4 Company/membership producers | Suite: `CompanyDecisionNotificationTests.*`, `MembershipNotificationTests.OwnerAndAdminDecisions_NotifyTheAffectedUser`, `ConcurrentOwnerAdminDecision_HasOneWinner`. Section 12: company/membership decisions via real JWT API with target DB counts for their own recipients (pending-company owner and affected employer members); no owner/member browser view. |
| 5 Broadcast security/audiences | Suite: `AdminBroadcastTests.Send_RequiresActiveDatabaseAdmin`, `Audiences_AreDatabaseRoleSnapshots`, `EmptyRoleAudience_IsValidationWithNoSideEffects`, `RecipientLimit_IsAtomic`; browser: pending/rejected received broadcasts, disabled excluded, one copy for dual role. |
| 6 Broadcast idempotency/atomicity | Suite: `BroadcastTransactionTests.SameKey_ReplaysOriginalResultWithoutReselecting`, `CommitAcknowledgementLost_ResolvesBySameKey`, `PostCommitPushFailure_DoesNotRollback`, `RecipientForeignKeyFailure_RollsBackEverything`; browser: unknown → same-key retry → `6 recipients notified.` with `broadcasts: 1`; busy `Sending…` lock. |
| 7 Circuit safety/recovery | Suite: `NotificationCircuitTests.DroppedHint_ReconcilesAtThirtySeconds`, `Signals_RequeryCountWithoutIncrementing`, `RealApplyAndRefresh_UseDistinctContextsWithoutEfConcurrencyFailure`; browser: dropped-hint recovery in 9.3 s, live signal convergence, focus preserved. Browser reconnect: bounded simulated socket cycle verified in section 8.4 (offline plus test-only `forceCloseConnection`, same-page convergence in 5.1 s); real network/outage recovery and reconnect backoff limits remain NOT VERIFIED; MySQL provider gates RUN; initial pre-fix result reported the in-flight defect, superseded by `30e5834` (section 11). |
| 8 Cross-tab behavior | Suite: `NotificationUiTests.ReadAction_RefreshesBadgeAndOtherCircuit`; browser: two owned candidate tabs converged on `7 unread of 9` after a single UI mark-read. |
| 9 Persistence/providers | Suite (SQLite): `BroadcastIntent_IsUniquePerAdmin`, `Recipient_IsUniquePerBroadcastButNullKeysRepeat`, `LegacyAlertUniquenessAndUserCascade_ArePreserved`, revision/CAS tests. Historical: MySQL NOT RUN (section 3). Current: MySQL preservation and seven real two-connection harness race modes RUN on approved isolated database (section 10). |
| 10 Browser/API/privacy | Suite: `NotificationApiTests.PersonalRoutes_RequireBearerButNotCandidateRole`, `BroadcastRoute_RequiresAdminAndReturnsRawResult`, `DerivedRoute_DoesNotExposeInheritedAlias`; `NotificationUiTests.EncodedPayload_IsNotRenderedAsMarkup`, `Inbox_RendersReturnedOrderAndUtc`; `NotificationCircuitTests.Broadcaster_DoesNotLogPayloads`; browser: composer confirmation/unknown/retry/new-intent/encoding/busy, inbox UTC/encoding/focus/responsive. Historical: production startup/JWT and real DB NOT RUN (section 3). Current: real production Program startup, JWT login, 401/200 route checks and admin broadcast replay RUN (section 10); authenticated production browser acceptance passed on the published app; section 12 closed the named bounded browser/API checks; physical real-network/backoff remains unverified. |

## 7. Rollout limits

- First release supports **one application process only**. The wrapper used sequential
  single-process runs with one synthetic identity per process to cover roles; that is a
  harness technique, not a supported multi-instance deployment.
- Historical: this record did not establish MySQL migration safety, real concurrency
  correctness, production JWT validation, or real recovery. Current: MySQL migration
  preservation, real concurrency races and production JWT validation are established in
  section 10. Still unverified: recovery from a real production network failure and exhaustive
  retry/backoff. Named bounded role/state/producer browser/API checks are closed in section 12;
  API-versus-button and screenshot limits are recorded there. The discovered in-flight
  contention defect received a narrow product fix and rerun recorded in the task SDD folder.
  The bounded wrapper-only socket cycle in section 8 is not a production transport gate.
- **Deferred observations (not triaged here).** Full ledger:
  `.superpowers/sdd/2026-11-28-realtime-notifications/progress.md` (ignored working file).
  Durable summary for final whole-branch review: Task 4 `ScriptedInbox.MarkReadAsync`
  failure-policy capture; Task 7 detach/history and cancellation-injection Minors; Task 8
  legacy whitespace-only resubmission; Task 9 added/deleted target tracking, argument count
  and timestamp assertions; Task 10 recipient-activity sampling and Pending-caller seed;
  Tasks 12/13 MySQL duplicate-code classification, DTO annotation coverage and optional
  response attributes; Task 14 `ab-summary` CSS and unknown Validation/Unauthorized mapping;
  plus the 320 px overflow from section 5.7, were revisited in section 8. Other observations were not silently discarded or changed.

## 8. Post-task UI/UX refinement (2026-11-30)

The user explicitly invoked `ui-styling` and `frontend-ui-engineering` after the 15 tasks.
Work stayed inside existing Blazor components and CSS: no packages, no React/Tailwind/shadcn,
no site-wide redesign, no public API, backend, schema or frozen payload/key changes.
Refinement base: `fa3e7405b24166268b7110e41a3aa2d7b2564e75`.

### 8.1 Audit and dispositions

| Observed issue | Affected user | Evidence | Disposition |
| --- | --- | --- | --- |
| Narrow inbox widened by long unbreakable titles and the `Mark read` button | Candidate/employer/admin at 320 px | shell 288 px, implicit grid track 404.8 px, document 421 px before; track 288 px, document 320 px after | Fixed with page-scoped grid minimums, wrapping and an action-row wrap |
| MyApplications long job title, interview link/notes and message rail spilled at 320 px | Candidate at 320 px | document 490 px before; 320 px after; rail internal overflow removed | Fixed with scoped wrapping plus `minmax(0, 1fr)` at <=1024 px |
| Admin composer summaries expanded with a 180-char title and 840-char content | Admin at any width | First confirmation probe: `.ab-summary` element width 7738 px; later Unknown/Committed probes: document `scrollWidth` 7795 px. Different metrics from separate probe runs; 241 px summary width at 320 px after | Fixed with one `.ab-summary dd` wrapping rule |
| Every `Mark read` button had the same accessible name; unread state was visual-only | Screen-reader users | ARIA tree showed identical `"Mark read"` names and no unread text in the inbox | Fixed with `aria-label="Mark read: <title>"` and visually-hidden `(unread)`; two renderer tests added |
| Navbar inbox link, focus order, composer announcements and disabled/new-intent states | All roles | One inbox link; solid focus outline on every Tab stop; `role=status`/`role=alert` present; send disabled while warned | No change: verified correct |
| Doc claimed `window.Blazor` was absent | Future readers/testers | Isolated-world `eval` cannot see page globals; main-world `eval` found `Blazor` and `_internal.forceCloseConnection` | Corrected in section 5.7 and below |

Composer probe values are intentionally not merged: `7738 px` was the `.ab-summary`
**element** width in the first Confirmation probe, and `7795 px` was the document
`scrollWidth` in later Unknown/Committed probes of the same unwrapped state. They are
different measurements from separate runs, not conflicting values of one metric.
Section 8.3 and the follow-up report keep each value attached to its probe.

### 8.2 Commands and counts (post-refinement)

```powershell
dotnet build hotjob/hotjob.csproj --configuration Release
# Build succeeded. 0 Error(s).

dotnet build .superpowers/sdd/2026-11-28-realtime-notifications/browser-host/BrowserHost.csproj --configuration Release
# Build succeeded. 0 Error(s). (after stopping the owned host that locked the DLLs)

dotnet test hotjob/Tests/hotjob.Tests/hotjob.Tests.csproj --configuration Release --no-restore --filter "FullyQualifiedName~NotificationTests|FullyQualifiedName~MyApplicationsPageTests|FullyQualifiedName~AuthNavigationUiTests|FullyQualifiedName~AdminBroadcastUiTests"
# Passed! - Failed: 0, Passed: 244, Skipped: 0, Total: 244, Duration: 21 s.

dotnet test hotjob/Tests/hotjob.Tests/hotjob.Tests.csproj --configuration Release --no-restore
# Passed! - Failed: 0, Passed: 1284, Skipped: 0, Total: 1284, Duration: 1 m 16 s.

git diff --check
# no output, exit 0
```

The two new tests were written first and watched fail (`Failed: 2`) before the Razor edits,
then passed (`Passed: 2`). They assert real rendered markup, not implementation strings.

### 8.3 Browser assertions and screenshots

Wrapper: the ignored disposable host, real components/services, synthetic identities,
isolated SQLite file, loopback-only, one identity per process. It also needed two real
product service registrations (`ICandidateService`, `IApplicationService`) and one disposable
`/__test/seed-application` endpoint so the actual MyApplications page could render; these are
harness-only and are not product or production `Program.cs` changes.

Measured with `browse.eval` in the main world after the final rebuild/hash match.
The pass criterion is **no content overflow inside the viewport**, not a strict root
`scrollWidth <= clientWidth`. At 320 px the baseline shell has `min-width: 320` while
`document.documentElement.clientWidth = 305` (classic scrollbar), so root `scrollWidth`
stays 320 even with no overflowing content. The meaningful check is that no
`.notifications-page` descendant has a right edge beyond `clientWidth + 1` (306 px);
controller independently measured inner 320, root client 305, root scroll 320,
`.notifications-page` track 288, and no main descendant right > 306. At wider widths
`scrollWidth == clientWidth` (753 / 1009 / 1425), so the simpler equality holds there.

| Viewport | Inbox before/after (document `scrollWidth`) | MyApplications before/after | Composer before/after (document `scrollWidth`) | Post-fix content check |
| --- | --- | --- | --- | --- |
| 320 | 421 -> 320 | 490 -> 320 | 7795 -> 320 | no main descendant right > 306; shell min-width 320 remains |
| 768 | 753 -> 753 | 753 -> 753 | 753 -> 753 | `scrollWidth == clientWidth` |
| 1024 | 1009 -> 1009 | 1009 -> 1009 | 1009 -> 1009 | `scrollWidth == clientWidth` |
| 1440 | 1425 -> 1425 | 1425 -> 1425 | 1425 -> 1425 | `scrollWidth == clientWidth` |

Root `scrollWidth` is used only as the before/after delta indicator. It is not claimed
to be `<= clientWidth` at 320 px, and `scrollWidth == innerWidth` there reflects the
baseline shell minimum rather than proof of absence of overflow.

Screenshots (ignored temp folder, `C:/Users/phat/AppData/Local/Temp/opencode/`):
`postui-before-320.png`, `postui-before-768.png`, `postui-before-1024.png`,
`postui-before-1440.png`, `postui-before-ma-320.png`, `postui-before-admin-confirm-320.png`,
`postui-after-admin-confirm-320.png`, `postui-after-admin-confirm-768.png`,
`postui-final-notifications-320.png` (and `...-768/1024/1440.png`),
`postui-after-my-applications-320.png` (and `...-768/1024/1440.png`).
Screenshots and DOM assertions are the evidence; no browser recording was needed.

### 8.4 Bounded disconnect/reconnect observation

Main-world evidence: `typeof window.Blazor === "object"`; keys include `disconnect`,
`reconnect`, `pauseCircuit`, `resumeCircuit`; `_internal.forceCloseConnection` is a function.
This is a **test-only internal hook**, not a production API. `Blazor.disconnect()` only sends
a beacon and was not used as evidence.

Timeline on one candidate page at 768 px, no navigation:

1. Page ready at about 00:07:04 UTC: `16 unread`, no `OfflineConvergeProbe`, socket connected.
2. `browse emulate(offline:true)` alone did not drop the established socket (as in section 5.7),
   so `window.Blazor._internal.forceCloseConnection()` was called in the main world. The
   reconnect modal opened, URL stayed `/notifications`, console showed failed offline
   `_blazor/negotiate` fetches and a WebSocket close.
3. While still offline, `POST /__test/notify?user=cand&title=OfflineConvergeProbe&signal=false`
   inserted row id 64 (confirmed by `/__test/state`) with **no** signal. DOM still showed
   `16 unread` and no probe text.
4. Online restored. Console showed a new `WebSocket connected` at 00:07:29.222. The probe
   appeared after 5066 ms with the same URL, modal closed and count now `17 unread`. This was
   about 25 s after circuit start, before the 30 s reconciliation timer, so the convergence
   is attributed to the reconnect, not to a timer that had already refreshed the row.

This does **not** prove production network-failure recovery, transport backoff limits, or
multi-process delivery. No secrets, external requests, real DB, Docker or production startup
were used.

### 8.5 Remaining gaps

Historical at section 8 time: MySQL migration/concurrency/JWT gates and production startup
were NOT RUN (section 3), and the disabled identity inbox, 10,000-recipient boundary and
transient DB failure had not been exercised in the browser. Section 12 supersedes those
statements for the named checks. Real network outage, reconnect backoff and physical transport
guarantees remain unverified. Long layout stress used synthetic unbroken tokens; normal product text is shorter.

### 8.6 Reviewer follow-up (docs only)

A separate reviewer approved the UI but flagged the stale group-7 phrase "Browser reconnect
NOT VERIFIED" in section 6, the `7738` vs `7795` composer values, and the `scrollWidth ==
innerWidth` pass criterion. All three are corrected above without new builds, browser runs,
product edits or process changes. Bounded simulated reconnect is verified; real network,
backoff and provider gates stay **NOT RUN**. The `7738`/`7795` values remain separate probe
measurements, and the 320 px pass check is descendant right <= `clientWidth + 1`, not root
`scrollWidth <= clientWidth`. Details are in the ignored follow-up report
`.superpowers/sdd/2026-11-28-realtime-notifications/post-task-ui-docs-followup.md`.

## 9. Final whole-branch review and verification

Reviewed code: `2f0e179f1aab65a3f83541447dfb93d15bedfa03`. A separate Hy4 reviewer
reviewed the complete feature range from baseline `9c68016` and found one required
cleanup defect: a failed application submission could leave its employer notifications
tracked for a later unrelated save. The single consolidated fix wave now detaches only
operation-owned application, history and notification instances on every uncommitted
exit, including cancellation. It preserves duplicate classification and unrelated Added work.

Controller review also fixed a test-helper defect: a held read operation now captures
both its gate selector and failure outcome before awaiting. Later-call flag changes
cannot change that operation's result. Four new regression cases cover the three
application failure/cancellation paths and the held operation.

The single scoped Hy4 re-review approved the fixes with no new required findings.
Controller independently reviewed the diff and mutation-tested both fixes: temporarily
skipping owned-notification cleanup and moving the helper outcome read after its await
made all four targeted cases fail their intended assertions. Both source files were
restored from owned snapshots with exact SHA256 matches before rebuilding.

Fresh controller commands on restored final source:

```powershell
dotnet build hotjob/Tests/hotjob.Tests/hotjob.Tests.csproj --configuration Release --no-restore --no-incremental --nologo
# Build succeeded. 0 errors, 9 unchanged warnings across product and tests.

dotnet test hotjob/Tests/hotjob.Tests/hotjob.Tests.csproj --configuration Release --no-build --no-restore --logger "trx;LogFileName=controller-final-restored.trx" --results-directory .superpowers/sdd/2026-11-28-realtime-notifications/controller-verification
# Passed: 1288, Failed: 0, Skipped: 0, Total: 1288. Exit 0.

git diff --check 9c680167857d814ff75522ffe40e4fb317f139a3..HEAD
# Exit 0.
```

No product UI/CSS changed in the final cleanup wave, so the preceding responsive
browser evidence remains scoped to those unchanged surfaces; browser checks were not
repeated after the service cleanup. Owned wrapper processes and browser tabs were
closed, and no listeners remained on ports 5177/5178.

Code review and available local verification are complete. **Release readiness remains
blocked:** MySQL migration preservation, real two-connection races/recipient deletion,
production JWT validation and approved production startup are NOT RUN. Real-network
recovery/backoff remains unverified; the simulated reconnect observation is not a
production guarantee. Existing dependency advisories remain unchanged and are not waived.


## 10. Approved isolated MySQL / production continuation (2026-11-30)

Detailed commands, exact fixture values, race errors, hashes, process ownership and
omissions are in the ignored report
`.superpowers/sdd/2026-11-28-realtime-notifications/task-15-provider-report.md`.
This section is the current gate headline; sections 3 and 9 stay as historical
NOT RUN records.

- **Target and safety.** The user approved only `hotjob_notification_verify` on the
  running local MySQL 8.0.44 service at `localhost:3306`. Target was absent before
  creation, created empty, migrated and preserved; no automatic drop. Original
  `hotjob` remained fingerprint-only: 33 tables / 75 users / 0 notifications /
  19 migrations at creation preflight, after baseline migration, after additive migration and at final verification. Connection strings were parsed
  in process (`DbConnectionStringBuilder.set_ConnectionString()/get_Item()`), required
  loopback and port 3306, and were rewritten to the exact target before every write
  or child start. Credentials never appeared in output or repository files.
- **Migration preservation (RUN).** `dotnet ef database update
  20261126154350_RestoreLegacyCompanyAndEmployerActivity` on the empty target
  (exit 0, 19 migrations), plan SQL fixture on the old schema, then
  `dotnet ef database update AddNotificationBroadcasts` (exit 0, two additive
  migrations, 21 history rows). Exact before/after notification values, interview
  fields and `Revision = 0` matched. Nullable `BroadcastId` keys coexisted;
  duplicate non-null recipient copies failed with MySQL 1062; legacy JobAlert
  uniqueness still failed with 1062; the restrictive broadcast FK failed parent
  delete with 1451; user-delete cascade removed only an owned synthetic row.
- **MySQL races (RUN).** Ignored scratch harness referenced the installed product
  project with separate providers/connections and TaskCompletionSource barriers.
  All modes exited 0: status-vs-close (offer survived, loser Conflict), owner-vs-admin
  membership (one winner, one audit, loser Conflict), identical interview updates
  (Revision 1, one `InterviewUpdated`, loser Conflict), same broadcast key
  (one submission/audit, original result replayed even after a real recipient was
  disabled), in-flight/replay (initial pre-fix abort/atomicity and original-key retry after commit; the
  intended Conflict classification was NOT proven in that run, superseded by `30e5834`
  strict verification in section 11), and recipient
  deleted after selection (MySQL FK failure with complete rollback, no
  submission/audit/notification/push).
- **Defect found (initial pre-fix result, superseded by `30e5834`).** Real MySQL in-flight same-key contention was not
  classified by `IsClaimContention` in that run. Server lock-wait (1205) is wrapped by Pomelo
  in an `InvalidOperationException` "transient failure" message; a client command
  timeout surfaces as `MySqlException` "Command Timeout expired"/"Query execution
  was interrupted". Both escaped as exceptions instead of the intended
  `Conflict("... in flight ...")`. Persisted state stayed clean and retry after
  commit was safe. No product change in that evidence-only task; the narrow fix and
  strict after-fix rerun are in section 11 and the SDD fix report.
- **Production startup and JWT (RUN).** One loopback process:
  `dotnet run --no-launch-profile --project hotjob/hotjob.csproj --configuration Release -- --urls http://127.0.0.1:5099`
  with both `DOTNET_ENVIRONMENT` and `ASPNETCORE_ENVIRONMENT=NotificationVerification`,
  target-only `ConnectionStrings__DefaultConnection`, synthetic JWT/Seed options and
  Google/VnPay/Email disabled. Target seeded only; original unchanged. Real JWT
  login returned 200 for synthetic admin and candidate; unauthenticated and invalid
  Bearer requests returned 401; personal inbox/unread-count returned 200; an admin
  broadcast through `/api/admin/notifications/broadcasts` returned 200 with
  BroadcastId 26 / 37 recipients and an identical same-key replay. The API response
  excerpt showed the broadcast title in the candidate inbox; no broader content claim is made.
- **Browser root cause and production acceptance (RUN).** The earlier `dotnet run`
  host used build outputs and served Blazor/reconnect JS as HTTP 500. Captured startup
  log (after the old host was explicitly stopped) proves the setup gap:
  `StaticAssetsInvoker` warned the app was not running against published output and
  `StaticAssetDevelopmentRuntimeHandler` threw `FileNotFoundException` for
  `hotjob/wwwroot/_framework/blazor.web.js` and
  `hotjob/wwwroot/Components/Layout/ReconnectModal.razor.js`. This was a launch-artifact
  gap, not an auth-code defect. A local `dotnet publish --no-restore` to the ignored
  `provider-acceptance/published-app` and one published-app process on the same
  target-only environment served `/js/auth.js`, `/_framework/blazor.web.js`,
  `/Components/Layout/ReconnectModal.razor.js`, `/_framework/blazor.server.js` and
  `/css/ReconnectModal.css` all HTTP 200 **before** login; console clean at that point.
  Real form login then worked:
  candidate inbox showed 1 unread with `datetime="2026-11-30T06:49:56.1451690Z"` and
  `30 Nov 2026, 06:49 UTC`; a second candidate tab authenticated from the refresh
  cookie and converged from `1 unread of 1` to `0 unread of 1` in 6 ms after a real
  mark-read. Admin UI login and `/admin/notifications` composer sent a Candidate
  audience broadcast, showing `38 recipients notified.`; both candidate tabs received
  `UI &lt;b&gt;browser&lt;/b&gt; probe` via live signal in 357/196 ms, with escaped
  markup. Focus stayed on `Mark read: Offline repair probe` while a server-side
  broadcast reordered the list. Console had 0 errors before offline emulation; expected
  `net::ERR_INTERNET_DISCONNECTED` entries occurred during the bounded reconnect run. The
  worker's bounded `offline`
  emulation did **not** drop the Blazor socket: the server-side probe arrived while
  `navigator.onLine` was false, so that run alone is not a reconnect proof.
- **Bounded published reconnect (controller, RUN).** On an established WebSocket
  (connected 07:31:35.073Z, page age 65.7 s, modal closed, 5 unread of 6), offline
  emulation plus the test-only `_internal.forceCloseConnection()` hook produced console
  "Connection disconnected." at 07:32:35.471Z and `net::ERR_INTERNET_DISCONNECTED`.
  One valid synthetic candidate row was inserted directly into the approved test database
  without invalidation; it stayed absent while offline (5 unread of 6, modal open).
  Online restore opened a new WebSocket at 07:32:40.512Z, modal closed, same URL, row
  present and 6 unread of 7 after 4,558 ms, inside the new 30-second window. Evidence:
  `controller-verification/task15-published-reconnect.json`. This is actual published-app
  bounded reconnect repair, NOT real-network or backoff-limit proof.
- **Coverage limits.** Covered: real form login, candidate inbox count/list/read, two-tab
  convergence, admin form login/composer, live signal, escaped encoding, UTC timestamp,
  focus and bounded reconnect. Remaining production gaps: pending/rejected-member and
  dual-role inbox surfaces, employer-side producer UI flows, candidate MyApplications
  interview UTC label, empty/busy/error state variants, disabled-account sign-out,
  transient DB failure handling, broadcast 10,000/10,001 recipient limits, and real
  network/backoff guarantees. All owned tabs closed; no system/firewall change or
  product JS replacement.
- **Process ownership.** The earlier build-output host (PIDs 20180/9592/1492) was
  explicitly stopped after ownership checks; its shell ended. The published host
  (`dotnet.exe` PID 23084, shell `sh_22b496ac10015Xc7PlL9T7ue0s`) was used for the
  controller spotcheck; its listener on 5099 is gone and the launching shell has exited.
  No host was relaunched by this continuation. Local publish used installed dependencies
  and changed no product source. Build-output product DLL SHA256
  `BDBAF9B50D14FA0397A569FE638A57539D9E0EFFDA767FBD0A8DE9F147108AA1`; published-app
  DLL SHA256 `2D7208FBE0BC8F69DF218D6C3BC06A7EE045527237E716B4A226AD3C18981826`.

## 11. Current fix verification and remaining gaps

- **Narrow code fix `30e5834`.** The claim-save catch in `AdminBroadcastService` admits the real Pomelo wrapper chain, and `IsClaimContention` accepts `1205`, `1213` and `-1` while excluding `1317` alone and caller cancellation. Four regressions build real `MySqlException` types by code, not message text: worker RED `Failed: 2, Passed: 2`, GREEN `Passed: 4`. Controller mutation reverted the catch and removed `-1`, giving `Failed: 2, Passed: 2` in `controller-verification/controller-mysql-contention-mutants.trx`, then restored exact source `27920F4F...`.
- **Fresh controller build and suite.** Controller non-incremental Release build: 0 errors, 9 unchanged warnings. Full suite `Passed: 1292, Failed: 0, Skipped: 0` in `controller-verification/controller-mysql-contention-restored.trx`. This supersedes the historical 1288 at `2f0e179`; it does not waive the release gaps below.
- **Strict real MySQL outcomes.** Both `in-flight` and `in-flight-client-timeout` modes on the approved `hotjob_notification_verify` target returned Conflict with the exact same-RequestId retry instruction, no escaped exception, no push, no audit/recipient rows, an uncommitted claim visible only on the locker connection, and safe original-key replay with no duplicate or partial write. Controller logs: `controller-verification/mysql-contention-in-flight-fixed.log` and `controller-verification/mysql-contention-in-flight-client-timeout-fixed.log`; worker and original failure logs remain preserved. Original database fingerprint unchanged (33 tables, 75 users, 0 notifications, 19 migrations); target retains 21 migrations.
- **Hash provenance.** Controller product, test-output product and harness-copy product SHA256 all `CC9EB23C584E0C2C82108C48F27FF016ABBAF851D25549DD0EDF1B3F95D5AD94` from its fresh restored-source build and probes. The earlier worker `01A6307B...` was the pre-controller artifact for the same source; each is labeled by provenance, not merged into one current inventory. Evidence: `.superpowers/sdd/2026-11-28-realtime-notifications/mysql-contention-controller-review.md` and `mysql-contention-fix-report.md`.
- **Still unwaived.** Physical real-network recovery and exhaustive retry/backoff remain unverified; those are the only transport gaps. Section 12 supersedes this section's earlier partial Task 15 Step 4 wording for the named bounded browser/API checks. Producer checks used production REST with real JWT rather than Blazor buttons where noted, some durable screenshots are contextual/cropped, and no blanket release-readiness claim is made. The bounded published-app reconnect in 4,558 ms is proven but is not real-network or backoff proof.

## 12. Remaining production browser acceptance (2026-11-30, BASE b44b108 / source 30e5834)

Detailed checklist, actions, rows, screenshots, fixture ownership and process cleanup are in
`.superpowers/sdd/2026-11-28-realtime-notifications/task-15-remaining-browser-report.md`.
This phase did not repeat completed migration/race/basic-login/cross-tab/reconnect/full-suite work.

**Supersession:** section 12 closes the named bounded role/state/producer browser/API checks that sections 1, 6, 7, 8.5 and 11 recorded as partial or NOT RUN. Those older lines remain as dated historical statements; no blanket physical-network or release guarantee is claimed. Durable screenshots are hash-copied into `.superpowers/sdd/2026-11-28-realtime-notifications/provider-acceptance/screenshots/`; originals in `C:\Users\phat\AppData\Local\Temp` were retained.

- **Approved target, one host at a time.** Current source was locally published into an owned
  ignored output (DLL SHA256 `E0F4F59FD44B859D909C81178BA30FE747862CEE7540E3A2FEB5F857949DCE39`),
  superseding the older published artifact. One published-app process served all five runtime
  assets HTTP 200 before each login with both `NotificationVerification` environments, target-only
  connection, synthetic JWT/Seed and external integrations disabled. Second host used a target-only
  `DefaultCommandTimeout=3` for bounded lock probes; no server-global timeout change. Original
  `hotjob` fingerprint stayed 33 tables / 75 users / 0 notifications / 19 migrations; target retains
  21 migrations. Both hosts and all owned tabs were closed; port 5099 free.
- **Named checks PASS.** Employer-only pending, rejected/inactive membership with active user, and
  dual-role accounts each reached their own inbox through real form login; one distinct nav link,
  own read access and no JobAlert item or foreign row. All/Candidate/Employer broadcasts matched DB
  role snapshots (157/45/89), with one dual-role copy and pending/rejected inclusion. Real UI
  application submit and real-JWT API status/interview create-update-cancel/manual message produced
  event rows visible in the candidate browser (MyApplications). Company and membership decisions
  notify the pending-company owner and affected employer members, not the candidate; those rows were
  verified by target DB counts and real JWT API only, with no owner/member browser view. MyApplications
  UTC/round/type/location/notes text was observed in browser tool output and corroborated by API dates;
  the named screenshot is contextual/cropped, not visual proof of that date. Disabling an owned logged-in
  account cleared private data and redirected to sign-in; the fixture was restored. Empty inbox,
  form and composer validation, busy Sending state, frozen unknown intent with exactly-once retry
  after release, and stale/retryable inbox recovery all passed under bounded target-only locks.
- **Recipient boundary PASS (last).** 9955 owned non-login users (no password hashes) in 500-row
  batches made the Candidate audience exactly 10000; a real admin broadcast committed 10000 copies
  with one submission and one audit. One more owned user made 10001; a new-key broadcast returned
  409 with zero submission/recipient/audit writes. Only that extra owned row was deactivated to
  restore the 10000 audience.
- **Product defects:** none found; no product fix attempted.
- **Still unwaived:** real-network recovery/backoff is NOT VERIFIED; the bounded published-app
  reconnect in 4,558 ms remains the limit proof. Lock-based busy/transient probes are synthetic
  target-only contention, not production outages. Only application submission used a Blazor button. Status/interview/manual-message used
  production REST with real JWT and their event rows were visible in the candidate browser.
  Company/membership used REST plus DB counts for their own recipients (owner and members), not a
  candidate or owner browser view. Four screenshots are contextual/cropped; UTC date proof came from
  browser DOM tool text plus API dates, not the image alone. No blanket release-readiness claim.
