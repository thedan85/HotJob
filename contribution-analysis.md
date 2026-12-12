# HotJob contribution analysis

## Scope and evidence

- **Analysis date:** 2026-12-07
- **Final-product reference:** Git tree `origin/dev` at `41f49c932493c0f5d991bf2201167a8c09f9e72e`, after fetching `origin`. This is a repository snapshot, not proof of what was deployed.
- **History:** all locally available local and remote-tracking branches were considered, including `origin/quang_branch`, `origin/phuong-admin`, `origin/dan`, `origin/phat`, `origin/main` and `origin/dev`. Branch-only work is distinguished from work reachable from the baseline.
- **Working tree:** local `dev` was at `17d5c76`, three commits behind the baseline. The existing modification to `hotjob/wwwroot/css/EmployerInterviews.css` and untracked `hotjob/Tests/hotjob.Tests/EmployerTests/InterviewsLayoutCssTests.cs` were not used as evidence of committed or released work and were not changed by this analysis.
- **Identity:** Dân = `thedan85`; Lộc = `miduhito`; Phát = `qwqntp`; Phương = `phuongnehuhu`; Quang = `RaitoTa`.
- **Attribution:** a named person below is the **recorded author** of the cited commit, not necessarily the sole human writer. A commit can bundle many tasks, be authored on someone else's behalf, or contain generated/AI-assisted work. Co-authorship, offline work, review and effort cannot be reconstructed reliably from Git alone. “Later” describes observed subsequent work; absence of a named later contributor means **not established**, not that nobody worked on it.
- **Final status:** “Present” means the named feature or related code exists in the baseline tree; it does **not** establish that all original lines survived, the feature works end-to-end, or it was deployed. “Changed/replaced” indicates a known later rework; “branch only” refers to the cited commit, not necessarily to the broader feature.
- This is a task-level reconstruction across the repository and available history, not a claim that every line, test, historical commit, or contribution outside Git has been individually attributed. Tests were not run for this report.

## Original assignments and their limitations

The user-provided assignment image identifies these initial responsibilities:

| Person | Original assignment in image |
|---|---|
| Dân | Job management; applicant management |
| Lộc | Candidate account management; viewing jobs |
| Phát | Employer accounts; become employer; view companies; realtime notifications |
| Phương | Company management; account management |
| Quang | Admin company management; job posting management; Admin job management |

“Job posting management” and “Admin job management” for Quang may refer to the same admin-jobs function; the image alone does not resolve this. These labels describe assignments, not exclusive ownership.

The repository's [`docs/task-assignment.md`](docs/task-assignment.md) defines **M1** auth/layout/admin, **M2** candidate résumé, **M3** jobs/search/saved jobs/reviews, **M4** applications/interviews/notifications and **M5** ML matching, but does **not name a person** for each module. Its early M1 design says an employer role is assigned without waiting for admin; current documentation distinguishes role onboarding from company approval. Do not treat that historical design as proof of current behavior or a personal assignment. Specific subtasks not named in the image are marked **not specifically documented** below; the M1–M5 label is a functional classification, not a named assignment.

## Task-level findings

Paths are relative to the repository root. A commit reference is evidence that its author changed the task's files; later contributors are identified by the cited commits, not inferred from total commits or lines.

### 1. Foundation, authentication and navigation

| Task and description | Original assignee | Recorded implementation / later work | Supporting evidence | Baseline status |
|---|---|---|---|---|
| Project foundation and data model: initial project, entities, seeders, migrations | Not specifically documented; shared M1 | Dân: `c95c78c`, `bb840ed`, `a9808de`; Phát also committed initial system files `5ee00f7`–`71dc3cc`; subsequent schema work is shared | `hotjob/Program.cs`, `hotjob/Data/ApplicationDbContext.cs`, `hotjob/Migrations/`, `project.sql` | Present, evolved; original ownership of each entity is uncertain |
| Candidate registration: registration page, account service and DB wiring | Candidate accounts: Lộc in image; shared M1 | Phát: `74ef087` implements frontend/backend registration; Lộc: `c7b6406` adjusts login/register navigation; further shared changes possible | `hotjob/Components/Pages/RegisterPage/RegisterPage.razor`, `hotjob/Controllers/AccountController.cs`, `hotjob/Services/Account/AccountService.cs` | Present, modified |
| Login/logout and Google OAuth | Candidate account: Lộc; shared M1, no named auth owner in repository plan | Phát: `3d7e4be` login/logout and tests, `7a02d90` Google login; Lộc `c7b6406` adjusts UI; Phương `dde29c7` changes disabled-account access | `hotjob/Components/Pages/LoginPage.razor`, `hotjob/Controllers/AuthController.cs`, `hotjob/Services/Authentication/`, `hotjob/Tests/hotjob.Tests/AuthTests/GoogleLoginTests.cs` | Present; integration availability depends on configuration |
| Account security: password change, recovery, email verification/change | Candidate account: Lộc | Lộc: `da6c99c` password change, `772b4d5` forgot/reset password with SMTP, `a871b79` email-change UI, `70681b1` and `796ab06` templates | `hotjob/Components/Pages/AccountSecurity.razor`, `hotjob/Components/Pages/ForgotPasswordPage.razor`, `hotjob/Services/Account/PasswordRecovery/`, `hotjob/Services/Account/EmailChange/`, `hotjob/Services/Email/` | Present; delivery depends on email configuration; full original backend authorship of each email-change service not established |
| Role-aware navigation and admin shell | Shared M1; not specifically assigned to an individual | Phát `9c68016` responsive role links; Dân `df708dd`, `10e566d`, `7f81e23`, `3810102` admin shell, mobile navigation and tables; Quang `54ee657` earlier admin nav | `hotjob/Components/Layout/NavMenu.razor`, `hotjob/Components/Pages/Admin/`, `hotjob/wwwroot/css/AdminConsole.css` | Present, evolved; no claim of exclusive ownership |

### 2. Candidate accounts, résumés and applications

| Task and description | Original assignee | Recorded implementation / later work | Supporting evidence | Baseline status |
|---|---|---|---|---|
| Candidate profile and résumé management | Lộc: candidate accounts; M2 has no named owner in repository plan | Phát `953341f` profile page and `95d378b` direct-service refactor; Dân `847fe48` changes résumé service/storage; Lộc `d5ae989`, `e59294b` profile navigation and remove attachment | `hotjob/Components/Pages/Profile.razor`, `hotjob/Services/Candidate/ResumeService.cs`, `hotjob/Services/Candidate/CvFileStorage.cs` | Present, shared and modified; original author of every CRUD operation not established |
| CV document extraction and AI-assisted parsing | Not specifically documented | Lộc `9d9217d`: PDF/DOCX extraction, rule-based parser, DeepSeek client, guards and tests | `hotjob/Services/Candidate/ResumeParsing/`, `hotjob/DTOs/Candidate/ParsedResumeDtos.cs`, `hotjob/Tests/hotjob.Tests/CandidateTests/ResumeParsing/` | Present in tree; external AI use depends on configuration; not independently exercised |
| Review parsed CV before saving | Not specifically documented | Lộc `ec01177` adds review UI and tests; Dân `f32e638` removes standalone Upload CV creation option, which is not evidence that all upload/parsing was removed | `hotjob/Components/Account/CandidateCvReview.razor`, `hotjob/Components/Account/ResumeReviewDraft.cs`, `hotjob/Tests/hotjob.Tests/ProfileTests/CandidateCvReviewTests.cs` | Review-related components present; standalone creation option changed |
| Application list and withdrawal | Dân: applicant management; candidate-side ownership not specifically named | Dân `5c5ad9e` candidate applications; Lộc `eb9eb38` server-side pagination; Lộc `3224c6f` cancellation/withdrawal lifecycle fixes | `hotjob/Components/Pages/MyApplications.razor`, `hotjob/Services/Candidate/ApplicationService.cs`, `hotjob/Tests/hotjob.Tests/CandidateTests/ApplicationServiceTests.cs` | Present, modified |
| Apply-time CV snapshot and status history | Dân: applicant management | Dân `c7c37a9`, `1a5373f`, `a73f5c9`, `62d13fe`: immutable snapshot, employer view, actor history and migration; Phát `b36286c` later strengthens status notifications under races | `hotjob/Services/Candidate/ApplicationService.cs`, `hotjob/Services/Employer/ApplicantService.cs`, `hotjob/Models/Application/`, `hotjob/Migrations/` | Present, evolved; verify exact UI/data semantics against baseline before relying on them |

### 3. Companies, employers and job discovery

| Task and description | Original assignee | Recorded implementation / later work | Supporting evidence | Baseline status |
|---|---|---|---|---|
| Browse companies and company detail | Phát: view companies | Phát `55ebd19`, `6e13ff4`, `f1ee87f`: company pages and job filtering by company ID; Phương `9c1ec9d`, `00c13d5` adds review/report work | `hotjob/Components/Pages/Companies.razor`, `hotjob/Components/Pages/CompanyDetail.razor`, `hotjob/Services/Company/CompanyService.cs` | Present, modified |
| Become employer and company onboarding | Phát: employer accounts and become employer | Phát `98a5baa` page and account flow; Lộc `2cdb835` improves onboarding; Phương `a8d79aa`, `5a09edd` works on company moderation and approval rules | `hotjob/Components/Pages/BecomeEmployerPage/BecomeEmployerPage.razor`, `hotjob/Services/Account/AccountService.cs`, `hotjob/Services/Employer/CompanyService.cs` | Present, shared; original “immediate role” and company-approval responsibilities should not be conflated |
| Employer job posting and job lifecycle | Dân: job management | Dân `191ec91`, `c6f7339` job posting/backend; Phát `7fdcb61` page calls service directly; Phương `0a7517d`, `5a09edd` approval workflow; Lộc `2cdb835` job form and `2574617` public visibility | `hotjob/Components/Pages/Employer/Jobs.razor`, `hotjob/Controllers/EmployerJobsController.cs`, `hotjob/Services/Job/JobService.cs`, `hotjob/Services/Common/PublicJobVisibility.cs` | Present, substantially changed by several contributors |
| Public jobs, detail, search and saved jobs | Lộc: view jobs; M3 has no named owner | Lộc `f8ffb14` show all jobs and `2574617` visibility; Phát `2a49366`, `cd06b19` search and skill query; Dân `d82e840` saved jobs and recommendations, `9ee152e` canonical route | `hotjob/Components/Pages/Jobs.razor`, `hotjob/Components/Pages/JobDetail.razor`, `hotjob/Components/Pages/SavedJobs.razor`, `hotjob/Controllers/JobSearchController.cs` | Present, shared; individual search subfeatures require finer history inspection |
| Company reviews and reporting | Phương: company management; M3 reviews not individually assigned | Phương `9c1ec9d` review features and `00c13d5` review-report queue; Dân `d82e840` also includes company reviews; Phương `9e659ae`, `52054de` later restricts/revises review access | `hotjob/Components/Pages/WriteReview.razor`, `hotjob/Components/Pages/MyReviews.razor`, `hotjob/Models/ReviewReport.cs`, `hotjob/Services/Company/CompanyService.cs` | Present, shared; do not assign the whole review subsystem exclusively to either person |

### 4. Employer ATS, interviews and notifications

| Task and description | Original assignee | Recorded implementation / later work | Supporting evidence | Baseline status |
|---|---|---|---|---|
| Employer applicant queue and status transitions | Dân: applicant management | Dân `53eba4d`, `e30efa0`, `c6f7339` ATS backend/pages; Phát `b36286c`, `b5487b7`, `e32e601` status race and cleanup fixes; Lộc `3224c6f` lifecycle corrections | `hotjob/Components/Pages/Employer/Candidates.razor`, `hotjob/Controllers/EmployerApplicantsController.cs`, `hotjob/Services/Employer/ApplicantService.cs`, `hotjob/Repositories/Employer/ApplicantRepository.cs` | Present and materially evolved |
| Interview rounds, schedule, cancellation and time zones | M4; Dân's applicant-management assignment is related, but no individual interview owner named | Dân `2c967fb` rounds and `c0145c3` change/cancellation notifications; Phát `a0ff053`, `dd5180a` notifications; Lộc `3224c6f`, `2cdb835` cancellation and Vietnam time | `hotjob/Components/Pages/Employer/Interviews.razor`, `hotjob/Services/Employer/InterviewService.cs`, `hotjob/Services/Common/VietnamTime.cs`, `hotjob/Migrations/20261126153109_InterviewRounds.cs` | Present, shared; later local uncommitted CSS/test excluded |
| Shared realtime inbox and session lifecycle | Phát: realtime notifications | Phát `0c107d0`, `4500e63`, `b7f9e9e`, `4fddd77`, `a10116e` inbox, identity and lifecycle handling; Dân `8c607a0` active-circuit delivery also contributes | `hotjob/Services/Notifications/NotificationInboxService.cs`, `hotjob/Services/Notifications/NotificationCircuitHandler.cs`, `hotjob/Components/Pages/Notifications.razor` | Present, shared |
| Recruitment and company-decision notification events | Phát: realtime notifications | Dân `1bd09e2`, `c0145c3` job closure/interview events; Phát `623a62f`, `a0ff053`, `c0184a0`, `98008c2` application, interview, company and membership events; Phương `4d64e7f` employer company-state notices | `hotjob/Services/Notifications/NotificationText.cs`, `hotjob/Services/Employer/NotificationService.cs`, `hotjob/Services/Admin/CompanyMemberNotifier.cs` | Present, shared; delivery guarantees cannot be inferred solely from file existence |
| Admin broadcast notifications | Phát: realtime notifications; admin broadcast not specifically assigned | Phương `dd6453d` admin catalogue/broadcast work; Phát `e19011d`, `e8f6125`, `1a557b2`, `d7291d5` persistence, transactional send, endpoint and composer | `hotjob/Components/Pages/Admin/AdminNotifications.razor`, `hotjob/Controllers/Admin/AdminNotificationsController.cs`, `hotjob/Services/Admin/TransactionalAdminBroadcastService.cs` | Present, both contributors recorded |

### 5. Administration, moderation and privacy

| Task and description | Original assignee | Recorded implementation / later work | Supporting evidence | Baseline status |
|---|---|---|---|---|
| First admin dashboard prototype | Quang: admin management; dashboard not separately named | Quang `9fc3d1b` adds `hotjob/Components/Pages/AdminDashboard.razor` and layout on `origin/quang_branch`; Dân `10e566d` and Phương `d5c00fe` later work on the admin shell/dashboard | Historical `9fc3d1b:hotjob/Components/Pages/AdminDashboard.razor`; baseline `hotjob/Components/Pages/Admin/AdminDashboard.razor` | **`9fc3d1b` is branch-only**, not an ancestor of `origin/dev`; a dashboard exists in baseline, but direct code inheritance from that prototype is unproven |
| Admin company list and approve/reject | Quang: Admin company management; Phương: company management | Quang `54ee657` introduces an Admin company page and basic status service; Phương `5ad2715`, `e7d2768`, `4de1a0c` reworks moderation, company detail and decision safeguards | `hotjob/Components/Pages/Admin/AdminCompanies.razor`, `hotjob/Components/Pages/Admin/AdminCompanyDetail.razor`, `hotjob/Services/Admin/CompanyAdminService.cs` | Feature present; Quang's initial implementation was modified/reworked, not safely described as unchanged |
| Admin jobs: list and removal | Quang: Admin jobs/job postings | Quang `54ee657` adds list and delete; Phương `5ad2715`, `9fe0981`, `10ab25b`, `815741a` changes moderation, removal and filters | `hotjob/Components/Pages/Admin/AdminJobs.razor`, `hotjob/Controllers/Admin/JobAdminController.cs`, `hotjob/Services/Admin/JobAdminService.cs` | Feature present; initial delete implementation subsequently reworked |
| Admin user and employer accounts | Phương: account management; Quang's `54ee657` also contains admin accounts | Quang `54ee657` adds `AdminAccounts.razor` and basic active toggle; Phương `dde29c7`, `81455c7`, `f6de201`, `4de1a0c` adds safeguards, employer and account views | `hotjob/Components/Pages/Admin/AdminAccounts.razor`, `hotjob/Components/Pages/Admin/AdminEmployers.razor`, `hotjob/Services/Admin/AdminUserService.cs` | Present, evolved; original Quang implementation is not necessarily intact |
| Admin auditing | Not specifically documented in initial image | Lộc `cd77002` adds audit model, service, page, migration and tests; Phát `ac93fb6` later addresses admin-audit gaps | `hotjob/Components/Pages/Admin/AdminAuditLogs.razor`, `hotjob/Services/Admin/AdminAuditService.cs`, `hotjob/Models/Admin/AdminAuditLog.cs` | Present, modified |
| Admin reporting, billing, disputes and privacy | Not specifically documented | Phương `d5c00fe` reports, `8de271e` billing, `97831fd` disputes and candidate data erasure; `78a9b5a` refund | `hotjob/Components/Pages/Admin/AdminReports.razor`, `hotjob/Services/Admin/AdminBillingService.cs`, `hotjob/Services/Admin/AdminPrivacyService.cs` | Related code present; completeness and operational use not independently verified |

### 6. Skills, matching and machine learning

| Task and description | Original assignee | Recorded implementation / later work | Supporting evidence | Baseline status |
|---|---|---|---|---|
| Admin skills taxonomy CRUD and validation | M5/M3 related; not individually assigned | Phát `66ddbcb`, `ec69ef0`, `e837482`, `406c3a0`, `291d3da`: reads, writes, restricted delete, controller and validation; Phương `dd6453d` admin catalogue UI; Dân `c2e6c2f` later admin-skills changes | `hotjob/Controllers/AdminSkillsController.cs`, `hotjob/Components/Pages/Admin/AdminSkills.razor`, `hotjob/Tests/hotjob.Tests/AdminTests/AdminSkillsControllerTests.cs` | Present, shared |
| Skill-based candidate search | M3/M5 related; not individually assigned | Phát `cd06b19`, `2a49366` skill-match query and candidate search controller; Dân `d35fd70` per-skill scoring | `hotjob/Controllers/JobSearchController.cs`, `hotjob/Tests/hotjob.Tests/JobTests/JobSkillMatchTests.cs`, `hotjob/Services/ML/MatchScoreService.cs` | Present, shared |
| ML.NET training and match prediction | M5; no person named in repository assignment | Dân `f46d0e2` synthetic training work, `d35fd70` per-skill scoring, `6a0de5d` active FastTree scoring; Lộc `7a7b9bb` separates skill coverage from ML prediction | `hotjob/Services/ML/SyntheticMatchTrainingService.cs`, `hotjob/Services/ML/MatchScoreService.cs`, `hotjob/Models/ML/MatchScore.cs`, `hotjob/Components/Pages/Admin/AdminModel.razor` | Present, changed; presence is not evidence of model accuracy or that a trained model is deployed |

### 7. Billing, integrations and persistence

| Task and description | Original assignee | Recorded implementation / later work | Supporting evidence | Baseline status |
|---|---|---|---|---|
| Candidate/employer Premium and VNPay checkout | Not specifically documented | Phát `1d879dd`, `9957dd6` Premium page/navbar; Dân `847fe48`, `04d2db9` payment plans, integration and tests; Lộc `26e7ed2`, `becde32` plan pricing/duration and badge; Phương `64e22ce` concurrent DbContext fix | `hotjob/Components/Pages/Premium.razor`, `hotjob/Components/Pages/Employer/Billing.razor`, `hotjob/Controllers/VnPayController.cs`, `hotjob/Services/Billing/VnPayService.cs` | Present, shared; successful live payment and credentials not verified |
| VNPay admin refund | Not specifically documented | Phương `78a9b5a` adds refund processing, payment changes, migration and tests | `hotjob/Services/Admin/AdminBillingService.cs`, `hotjob/Services/Billing/VnPayService.cs`, `hotjob/Migrations/20261129040933_AddPaymentRefund.cs`, `hotjob/Tests/hotjob.Tests/BillingTests/VnPayRefundTests.cs` | Related code present; provider connectivity and production operation not verified |
| Database migrations, seeding and transactional integrity | Shared infrastructure; no individual owner documented | Dân `a9808de`, `f81f1ad`, `847fe48`, `62d13fe`, `2c967fb`; Phát `74ef087`, `e19011d`; Lộc `cd77002`, `9d9217d`; Phương `00c13d5`, `78a9b5a` each change relevant data models/migrations | `hotjob/Data/ApplicationDbContext.cs`, `hotjob/Data/IdentitySeeder.cs`, `hotjob/Migrations/`, `hotjob/Models/` | Present, shared; attribution is to cited changes, not ownership of the whole database |
| SMTP email and external CV parser | Not specifically documented | Lộc `772b4d5`, `70681b1`, `796ab06` recovery/template work and `9d9217d` DeepSeek client/parser; Phát `7a02d90` Google auth is a separate integration | `hotjob/Services/Email/SmtpEmailSender.cs`, `hotjob/Services/Candidate/ResumeParsing/DeepSeekResumeClient.cs`, `hotjob/Program.cs` | Integration code present; actual services, secrets and runtime behavior not verified |

### 8. Tests, documentation and design artifacts

| Task and description | Original assignee | Recorded implementation / later work | Supporting evidence | Baseline status |
|---|---|---|---|---|
| Authentication, registration and admin testing | Testing not individually assigned | Phát `3d7e4be`, `7a02d90` auth tests; Phương `5726d2b`, `da30ecb`, `5ad2715` management/admin tests; Lộc `cd77002` audit tests | `hotjob/Tests/hotjob.Tests/AuthTests/`, `hotjob/Tests/hotjob.Tests/AdminTests/` | Test files present; tests were not executed for this analysis |
| Candidate, employer, ML and payment tests | Testing not individually assigned | Dân `847fe48`, `2c967fb`, `f46d0e2`; Lộc `9d9217d`, `ec01177`, `3224c6f`, `7a7b9bb`; Phương `78a9b5a` contribute tests in their respective commits | `hotjob/Tests/hotjob.Tests/CandidateTests/`, `EmployerTests/`, `MLTests/`, `BillingTests/` | Test files present; passing status unknown |
| Realtime and notification testing | Phát: realtime notifications; tests not separately assigned | Phát `2f0e179`, `0c107d0`, `a0ff053`, `d7291d5` include tests; Dân `b103fd6` test-clock change; Lộc `3224c6f` notification regression tests | `hotjob/Tests/hotjob.Tests/NotificationTests/`, `hotjob/Tests/hotjob.Tests/EmployerTests/` | Test files present; passing status unknown |
| Specifications, assignment and project docs | Not individually assigned | Dân `47c643f`, `407ea7f`, `dcdcb3b` task/design/README; Phát `3279972`, `5f36579`, `1dcb3b0` specs/plans; Phương `da53b54`, `a5cfea4` admin docs; Lộc `17d5c76` reorganizes docs/index | `docs/task-assignment.md`, `docs/specs/`, `docs/testing/realtime-notifications.md`, `docs/README.md`, `README.md` | Present; documents record intent and may not match every later implementation |
| Visual design and presentation | Not individually assigned | Phương `1c5d488` commits Figma/PDF and slides; Dân `65d72a8` early design preview | `figma/HotJob.pdf`, `slides/HotJob thuyet trinh nhom 08.pptx`; historical `65d72a8` | Artifacts present; authorship of design content beyond commit metadata is uncertain |

## Cross-cutting observations

1. **Shared work is normal:** Admin company and jobs have evidence from Quang and later extensive work by Phương; admin UI also has Dân's changes. Notification delivery and events involve Phát, Dân, Lộc and Phương in different parts.
2. **Do not equate a feature name with exclusive ownership:** Dân's ML training and Lộc's later semantic fix are different contributions; Lộc's CV parsing and Dân's application-time CV snapshot are also distinct.
3. **Quang's two commits should not be treated as zero contribution:** `54ee657` contributes admin accounts, company and jobs code in history reachable by `origin/dev`; `9fc3d1b` is only on `origin/quang_branch`. A path existing today does not prove how much of its original implementation survives.
4. **Remote-tracking update:** `git fetch origin` updated the remote-tracking `dev` and `phat` refs for this analysis; it did not switch or modify the local branch. No commit or push was made.
5. **Limits:** No PR discussion, issue tracker, chat, external design history, deployments, or work done under another identity was independently reviewed. The assignment image supplied in the conversation is not itself a tracked repository file. Some commits bundle multiple features and do not prove which contributor performed each line. A deeper per-line/blame and PR review would be required for finer credit.

## Reproduction

```sh
git log --branches --remotes --no-merges --format='%h | %ad | %an | %s' --date=short
git show --stat 54ee657
git branch -a --contains 9fc3d1b
git branch -a --contains 54ee657
git ls-tree -r --name-only origin/dev hotjob/Components/Pages hotjob/Services hotjob/Controllers
git log --all -- hotjob/Components/Pages/Admin/AdminCompanies.razor
```

These commands are read-only except that refreshing remote-tracking history separately with `git fetch origin` changes local Git refs.
