# Task 3 — Email flow inventory & forgot-password delivery diagnosis

Date: 2026-12-14 · Repo: `HotJob` · Project: `hotjob` (net10.0, Blazor Server, ASP.NET Core Identity, MySQL/Pomelo, MailKit 5.0.0)

Method: static read-only audit of the whole solution. The app was **not** started, no email was sent, the real database was **not** queried, and no file was modified except this report. `.env.local` was inspected only to report key presence/emptiness, masked values (first 4 chars + `****`), and non-secret derived facts (scheme, equality, port, length). No secret value is printed.

Headline: the forgot-password request is intentionally "fire-and-forget" behind an in-memory channel, the UI always returns the same neutral notice, and every SMTP failure is reduced to a `Warning` line containing only the **exception type**. With today's `.env.local`, the real `SmtpEmailSender` is selected in Development — so the most likely failure is at the Gmail SMTP/auth boundary (or an environment where `.env.local` was never loaded), not a missing code path.

---

## 1) Email flow inventory table

Only seven call sites in the solution reach `IEmailSender.SendAsync`. All of them resolve the same single DI registration (`hotjob/Services/Email/EmailRegistration.cs:11-22`).

| Trigger | Condition (all must pass) | Recipient / purpose | Code path (file:line) | Sender used in Dev (current config) |
|---|---|---|---|---|
| New self-registration (`POST /api/account/register`) | User created; `BaseUrl` resolvable; sender is **not** a fake; user active, not already confirmed, email present; security-stamp rotation succeeds | New user's address — verification link | `hotjob/Controllers/AccountController.cs:118-130` → `hotjob/Services/Account/AccountService.cs:105-106` → `hotjob/Services/Account/EmailVerification/RegistrationVerificationDelivery.cs:21-44` (send at `:43`) | `SmtpEmailSender` (real). Falls back to `DevelopmentEmailSender` if any `Email__Host/Username/Password` is missing. |
| "Resend verification email" on login page / `POST /api/account/resend-verification` | Valid email; rate limiter; `BaseUrl` resolvable; queue not full; user exists + active + not confirmed; then same delivery conditions as above | Requested address — verification link | `hotjob/Components/Pages/LoginPage.razor:163-166` → `hotjob/Controllers/AccountController.cs:17-25` → `hotjob/Services/Account/EmailVerification/VerificationResendService.cs:25-35` (queue) → `:38-64` (worker) → `RegistrationVerificationDelivery.cs:43` | `SmtpEmailSender` |
| **Forgot password — Blazor page** `/forgot-password` | Valid email; cancellation token clear; rate limiter allows; `PublicBaseUrlProvider.Resolve` returns a URL; queue not full; then in worker: user exists, `IsActive`, **has a local password**, stamp rotation succeeds | Account email — password reset link | `hotjob/Components/Pages/ForgotPasswordPage.razor:1-9` → `hotjob/Components/Account/ForgotPasswordSection.razor:31-47` (call at `:37`, via `CircuitDbGate`) → `hotjob/Services/Account/PasswordRecovery/PasswordResetService.cs:24-39` → `PasswordResetWorker.cs:8-27` → `hotjob/Services/Account/PasswordRecovery/PasswordResetDelivery.cs:17-45` (send at `:38`) | `SmtpEmailSender` |
| **Forgot password — API** `POST /api/account/forgot-password` | Same as above | Same | `hotjob/Controllers/AccountController.cs:27-39` → same service/worker/delivery chain | `SmtpEmailSender` |
| Registering an address that already exists | `emailSender` injected (it is, since DI registers it); existing user's email non-empty | Existing address — "account already exists; sign in or reset" notice | `hotjob/Services/Account/AccountService.cs:142-179` (send at `:154`, catch+Warning at `:161-164`) | `SmtpEmailSender` |
| Change email — verification code (candidate profile) | Authenticated, active, confirmed candidate with password and no external login; current password OK; new email valid/free; delivery charge/lock checks; sender **must not** be a fake sender (otherwise `InvalidOperationException`) | **New** address — 6-digit code | `hotjob/Services/Account/EmailChange/EmailChangeService.cs:34-77` (send at `:65`) → `hotjob/Services/Account/EmailChange/EmailChangeEmail.cs:8-17` (send at `:16`) | `SmtpEmailSender` (with a fake sender this flow hard-fails by design) |
| Change email — completion notice to old address | After the email-change transaction commits; failure only logged | **Old** address — "your email was changed" | `hotjob/Services/Account/EmailChange/EmailChangeService.cs:107-111` → `EmailChangeEmail.cs:19-23` (send at `:22`) | `SmtpEmailSender` (no fake-sender guard here, unlike the code email) |

Things that look like email but are **not**:

- Application status changes, interview invites/updates, job alerts, in-app broadcasts and admin notices are **in-app notifications only** (`Services/Notifications/*`, `Services/JobAlerts/*`, `Services/Employer/NotificationService.cs`) — no `IEmailSender`, `MailKit`, `SmtpClient` or mail HTTP client there.
- `hotjob/Services/Admin/AdminUserService.cs:100` calls `GeneratePasswordResetTokenAsync`, but it immediately resets to a generated temporary password and **returns it to the admin** (`:132`); no email is sent.
- No SendGrid / Resend / Mailgun packages or HTTP mail API calls; the only mail library is `MailKit` (`hotjob/hotjob.csproj:30`). No outbox/email-log table, no `IEmailSender<TUser>`, no `IdentityNoOpEmailSender`.

### Which `IEmailSender` is registered

`hotjob/Configuration/ResumeParsingRegistration.cs` is the "AddX-style" pattern, but the mail registration is `EmailRegistration.AddRecoveryEmail`, called once at `hotjob/Program.cs:37`. Selection logic (`hotjob/Services/Email/EmailRegistration.cs:10-22`):

- `Host`, `Username` **and** `Password` all non-whitespace → `SmtpEmailSender` (real SMTP; any environment). *This is the current Development state.*
- Otherwise, if `IsDevelopment()` → `DevelopmentEmailSender` — **logging-only fake**: it writes the full body at `Information` and returns without sending (`hotjob/Services/Email/DevelopmentEmailSender.cs:7-13`).
- Otherwise → `NotConfiguredEmailSender` — **fake**: logs one fixed `Warning`, returns without sending (`hotjob/Services/Email/NotConfiguredEmailSender.cs:5-9`).

**Flag:** `.env.local` is loaded **only in Development** (`hotjob/Configuration/DevelopmentEnvironmentFile.cs:9`) and `appsettings.json` has **no `Email` section**. Therefore in Production/Staging the keys are absent unless injected by real process environment variables, and the app silently uses `NotConfiguredEmailSender`. There is no `IdentityNoOpEmailSender`, but `DevelopmentEmailSender` / `NotConfiguredEmailSender` are exactly that class of fake sender.

---

## 2) Forgot-password trace with branches

**Entry → enqueue (request path, deliberately does no account lookup and no SMTP — comment at `PasswordResetService.cs:27`):**

`ForgotPasswordSection.razor:37` (or `AccountController.cs:37`) → `PasswordResetService.RequestPasswordResetAsync` (`PasswordResetService.cs:24-39`).

Branches that skip enqueue/sending, all returning the same neutral notice (`:38`):

1. `:29` — `cancellationToken.IsCancellationRequested`.
2. `:30` — email null/empty/>254 chars or fails `EmailAddressAttribute`.
3. `:31` — `limiter.TryAcquire(address, caller.IpAddress)` false (rate limit details below).
4. `:31` — `link.ResolveBaseUrl(baseUrl)` returns `null` → `PublicBaseUrlProvider.cs:9-17`: missing/invalid `App:BaseUrl`, and in non-Development an `http` fallback origin is rejected (`:34-37`). Logs `Email link skipped: App:BaseUrl is missing or invalid` at `Warning`.
5. `:32-35` — bounded channel full (capacity 100, `BoundedChannelFullMode.Wait`, `PasswordResetQueue.cs:9-12`) → only `PasswordResetService` logs `Password reset enqueue dropped: queue full.`

**Worker → delivery (background, decoupled from the HTTP/circuit request):**

`PasswordResetWorker` is a `BackgroundService` registered at `PasswordResetRegistration.cs:29`. `PasswordResetWorker.cs:12-17` reads the channel, creates a **fresh DI scope per job**, and calls `PasswordResetDelivery.DeliverAsync`. Its outer/inner catches log `Password recovery job failed ({FailureType}).` (`:22`) and continue with the next job.

`PasswordResetDelivery.DeliverAsync` (`PasswordResetDelivery.cs:17-45`) branches:

6. `:21` — cancellation requested.
7. `:23` — `user is null` **or `!user.IsActive`** **or `!await userManager.HasPasswordAsync(user)`** → **silent `return`, no log at all**. This is the branch for disabled accounts and Google-only accounts (created without a password at `AuthService.cs:383-406`).
8. `:26-31` — `UpdateSecurityStampAsync` failed → `Password reset delivery stamp rotation failed.` (`Warning`), no send.
9. `:33-38` — token generated (`GeneratePasswordResetTokenAsync`), Base64Url-encoded, link built by `PasswordResetLink.Build` (`PasswordResetLink.cs:7-9`), template rendered, then `await sender.SendAsync(...)`.
10. `:40` — cancellation swallowed without log.
11. `:41-44` — **any other exception** (including SMTP failure) → `Password recovery delivery failed ({FailureType}).` (`Warning`) and swallowed; the caller never learns.

**Sender behavior:** current DI resolves `SmtpEmailSender`. Its `try` (`SmtpEmailSender.cs:16-34`) connects with `SecureSocketOptions.StartTls` on `:30`, authenticates on `:31`, sends on `:32`, disconnects on `:33`; deadline 30 s (`:18-19`), client timeout 15 s (`:21`). Its `catch` (`:35-40`) logs **only the exception type** — `SMTP email delivery failed ({FailureType}).` — deliberately discarding the message/stack (security choice, asserted by `Tests/.../EmailTests.cs:16-37`), then throws a generic `InvalidOperationException("Email delivery failed.")`, which branch 11 above swallows.

**Reset consumption (separate request, after the link is clicked):** `PasswordResetService.Reset.cs:13-83` validates email/token (`:17-27`), rejects inactive/no-password users (`:36-40`), verifies the token before any password check (`:44-49`), rejects reuse of the current password (`:51-52`), resets and revokes sessions (`:56-74`), and logs `Password reset failed ({FailureType}).` on exception (`:80`). These branches do **not** affect delivery.

**`EmailConfirmed` is NOT part of the reset path.** `PasswordResetDelivery` never checks it; `ResetPasswordAsync` checks only `IsActive` and `HasPasswordAsync`. So `EmailConfirmed = false` does **not** explain a missing reset email.

**Likely `EmailConfirmed` values in the DB (code/seed only, no DB queried):**

- Self-registered users: `EmailConfirmed = false` at `AccountService.cs:50`; login is blocked for them at `AuthService.cs:86-88` (even though `Program.cs:141-151` never sets `SignIn.RequireConfirmedAccount`).
- Seeded admin/candidate/demo/catalog/reviewer users: `true` (`IdentitySeeder.cs:109`, `:139`; `DemoSeeder.cs:956`).
- Google-created users: `true` and **no local password** (`AuthService.cs:402-406`).
- A confirmation flow exists: `ConfirmEmail.razor:1,59-69`, `EmailVerificationService.cs:20`, `RegistrationVerificationDelivery.cs:21-44`. But it returns `false` without sending when the sender is a fake (`:30`) or `App:BaseUrl` is unresolved (`:27`). The 2026-12-05 audit (`docs/audits/feature-verification-2026-12-05.md:12`) records that verification mail could not arrive then; `.env.local` now has mail keys, so that audit is stale — accounts created before the config was added may still be unverified.

---

## 3) Email configuration and delivery

Options class: `hotjob/Services/Email/EmailOptions.cs:3-10` — `Host`, `Port` (default 587), `Username`, `Password`, `From`. Section name: **`Email`**. Registered with `services.Configure<EmailOptions>(configuration.GetSection("Email"))` at `EmailRegistration.cs:10` (plain `Configure<T>`/`Bind`, **no** validation, **no** `ValidateOnStart`).

Key names: process environment uses the native `Email__Host` form; the custom loader converts double underscores to `:` (`DevelopmentEnvironmentFile.cs:30`). Loader search order: `ContentRootPath/.env.local`, `currentDir/.env.local`, `currentDir/hotjob/.env.local` (`:11-16`); it runs **only in Development** (`:9`); real process env/command line win, and appsettings keys that are non-empty win over `.env.local` (`:32-37`). Here `appsettings.json` has no `Email` section, so all Email keys come from `.env.local`.

| Key | Expected name (env / config) | Found at runtime? | Masked value / derived non-secret facts |
|---|---|---|---|
| SMTP host | `Email__Host` / `Email:Host` | Yes — `.env.local` (Dev only); not in appsettings | `smtp****` — 14 chars, contains `gmail`, starts `smtp`, ends `.com` (i.e. `smtp.gmail.com`) |
| SMTP port | `Email__Port` / `Email:Port` | Yes — `.env.local` | `587****` — parses to 587 (not 465) |
| SMTP user | `Email__Username` / `Email:Username` | Yes — `.env.local` | `naka****` |
| SMTP password | `Email__Password` / `Email:Password` | Yes — `.env.local` | `phll****` — length 16, no whitespace (app-password-shaped) |
| From address | `Email__From` / `Email:From` | Yes — `.env.local` | `naka****` — case-insensitively **equal to Username** |
| Public base URL | `App__BaseUrl` / `App:BaseUrl` | Yes — `.env.local` (Dev only) | `http****` — scheme `https`, host not localhost/127.0.0.1, no path beyond `/` |
| Reset token lifetime | `PasswordReset__TokenLifetime` / `PasswordReset:TokenLifetime` | Not in `.env.local` or appsettings | default `TimeSpan.FromHours(1)` (`PasswordResetOptions.cs:5`); bound with validation at `PasswordResetRegistration.cs:12-15` |
| Log levels | `Logging:LogLevel:Default` | Yes — `appsettings.json:5-9`, `appsettings.Development.json:3-8` | `Information` (Microsoft.AspNetCore = `Warning`) |
| Environment | `ASPNETCORE_ENVIRONMENT` | Not set in the shell; both launch profiles set `Development` (`launchSettings.json:9-11,18-20`) | `.env.local` is **not** consulted by the host when deciding the environment (loaded after host build) |

**SMTP correctness:**

- 587 + `SecureSocketOptions.StartTls` is the correct combination (`SmtpEmailSender.cs:30`); a 465 config would need `SslOnConnect` and would fail — not the case here.
- Gmail requires a 16-character **App Password** with 2FA enabled (`.env.example:31-32`); the configured password is 16 chars with no whitespace, which is consistent — but a value of that shape is not proof it is still valid/revoked-free.
- `From` equals the authenticated account — good; Gmail rejects mismatched senders, so this is not the problem.
- No custom `ServerCertificateValidationCallback` → default TLS certificate validation applies. Timeouts are 15 s (client) / 30 s (linked deadline) — `:18-21`.
- `.env.local` was last modified 2026-12-14 11:05 (today); the December 5 audit says the keys were absent then, so the current values appear recent and may never have been exercised.

**try/catch and delivery mode:**

- Every send failure is caught and only logged at `Warning` with an exception **type** — `SmtpEmailSender.cs:38`, `PasswordResetDelivery.cs:43`, `PasswordResetWorker.cs:22`, `AccountService.cs:163`, `EmailChangeService.cs:73,98,110`, `RegistrationVerificationDelivery.cs:49`. No exception message or stack is logged (intentional, tested).
- The request path is not fire-and-forget at the `SendAsync` call (it is `await`ed in `PasswordResetDelivery`), but the request itself only enqueues; the actual send happens later on a hosted worker, so the UI cannot observe success or failure. There is no retry and no durable outbox — a failed send is lost.
- **Console visibility:** with `Default = Information`, `warn: hotjob.Services.Email.SmtpEmailSender[0] SMTP email delivery failed (SmtpException).` and `warn: hotjob.Services.Account.PasswordRecovery.PasswordResetDelivery[0] Password recovery delivery failed (InvalidOperationException).` will appear in `dotnet watch` output. Silent branches (`:23` in `PasswordResetDelivery`, rate-limit drop in `PasswordResetService.cs:31`) produce **no** log at all. `DevelopmentEmailSender`'s full-body `Information` line will **not** appear now that the real SMTP sender is selected.

---

## 4) Ranked causes + manual verification steps

| # | Most likely cause | Evidence (file:line) | Cheap manual verification (no app run needed unless stated) |
|---|---|---|---|
| 1 | **Gmail SMTP auth/relay rejects the credentials** — app password revoked/replaced, 2FA app password never generated, Gmail blocking the sign-in, or "From" alias not accepted. The failure is swallowed, so the UI still shows the neutral notice. | Config points to `smtp.gmail.com:587`; `SmtpEmailSender.cs:30-33,35-40`; `PasswordResetDelivery.cs:38,41-44`; `ForgotPasswordSection.razor:18,31-47` always shows success | In `dotnet watch` console look for `SMTP email delivery failed (SmtpException)` / `Password recovery delivery failed (InvalidOperationException)`. Check the Gmail account's **Sent** folder (From = that account). Re-issue a fresh 16-char Google App Password (Google Account → Security → 2-Step Verification → App passwords) and put it in `Email__Password`. Confirm 2FA is on. |
| 2 | **App not running in Development** → `.env.local` never loaded → no `Email` keys (fake `NotConfiguredEmailSender`) **and** no `App:BaseUrl`, so `PublicBaseUrlProvider` rejects the fallback origin and **no job is even enqueued**. | `DevelopmentEnvironmentFile.cs:9`; `Program.cs:36-37`; `PublicBaseUrlProvider.cs:9-17,34-37`; `PasswordResetService.cs:31`; `appsettings.json` has no `Email` section | Look for `Email link skipped: App:BaseUrl is missing or invalid` or `Email delivery is not configured...` warnings. Confirm `dotnet watch` uses the `http`/`https` launch profile; if you used `--no-launch-profile`, pass `ASPNETCORE_ENVIRONMENT=Development` (and export `App__BaseUrl`, `Email__Host`, `Email__Username`, `Email__Password`, `Email__From` as real env vars, since `.env.local` won't load). |
| 3 | **Target account is ineligible** — `IsActive = 0` or no local password (Google-only account, anonymized, or admin-disabled). This branch returns with **zero log output**. | `PasswordResetDelivery.cs:23`; Google users are created without a password at `AuthService.cs:383-406`; admin disable flow elsewhere | In the DB check `AspNetUsers.IsActive` and that `PasswordHash` is non-NULL for the exact email you typed. Retest with an account created through `/register` that you can sign into with a password. |
| 4 | **Rate limiter silently drops the request** — 10 attempts per IP per 10 min and 60 s cooldown per email; the limiter is a singleton shared with verification resend, and a missing SignalR connection IP degrades to `"unknown"` (one shared bucket). | `PasswordResetRateLimiter.cs:31-42`; `PasswordResetCallerContext.cs:15-23`; `PasswordResetService.cs:31` (no log on this drop) | Wait >10 minutes, do not resend within 60 s, and retry once from a different network/browser. If it then works, this was it. Watch for `Password reset enqueue dropped: queue full.` (only the full-queue case is logged). |
| 5 | **Network/TLS failure reaching Gmail** — outbound TCP 587 blocked/proxied, or certificate validation failure under a MITM proxy. Surfaces as a SMTP exception *type* only. | `SmtpEmailSender.cs:30-33`, default cert validation, `:18-21` timeouts | `Test-NetConnection smtp.gmail.com -Port 587` from the machine running `dotnet watch`. Check the warning's exception type: `SmtpException`/`IOException`/`TimeoutException`/`AuthenticationException`. |
| 6 | **Message sent but filtered outside Spam** — recipient-side quarantine/rules, or a typo in the destination address. | `PasswordResetDelivery.cs:35,38` uses `user.Email` from the DB, not the typed string | Compare the exact stored `AspNetUsers.Email` with the address you entered. Check the sending Gmail account's Sent folder to confirm whether a message was actually generated. |

Explicitly ruled out by code: `EmailConfirmed = false` (not checked on this path), no `IdentityNoOpEmailSender` in use, no SMTP call missing an `await` at the send site, and no outbox table that could be stalled. The "no error" you see is by design (`PasswordResetService.cs:20-21,38` and `ForgotPasswordSection.razor:16-19`).

---

## 5) Proposed fix diff (NOT applied — text only)

Top cause = Gmail SMTP credentials/transport failing while every failure is hidden behind a neutral UI and a type-only log. Minimal fix: (a) install a valid Google App Password and set a public HTTPS `App:BaseUrl`, and (b) make the failure diagnosable without leaking credentials or exception payloads.

**(a) Config change — `hotjob/.env.local` (values below are placeholders; fill with your own secret; do not commit):**

```diff
  # Password recovery email
  Email__Host=smtp.gmail.com
  Email__Port=587
  Email__Username=<your-full-gmail-address>
- Email__Password=phll****                 # current 16-char value — replace it
+ Email__Password=<fresh-16-char-google-app-password>   # Google Account > Security > 2-Step Verification > App passwords
  Email__From=<your-full-gmail-address>    # must equal Email__Username
  App__BaseUrl=https://<your-public-host>  # must be HTTPS unless localhost in Development
```

If the app is ever started without the Development launch profile, export these same keys as real process environment variables (the `.env.local` loader only runs in Development).

**(b) Code change — `hotjob/Services/Email/SmtpEmailSender.cs`** (log non-secret connection context plus exception type; keep the existing rule of never logging exception messages or credentials):

```diff
         catch (Exception exception)
         {
             // SMTP exception text (including authentication responses) is untrusted.
-            logger.LogWarning("SMTP email delivery failed ({FailureType}).", exception.GetType().Name);
+            logger.LogWarning(
+                "SMTP email delivery failed ({FailureType}) host={Host} port={Port} from={From} secure=StartTls.",
+                exception.GetType().Name,
+                options.Value.Host,
+                options.Value.Port,
+                options.Value.From);
             throw new InvalidOperationException("Email delivery failed.");
         }
```

**(c) Optional durability improvement (separate change)** — persist `PasswordResetJob` to an outbox table and retry with backoff instead of the in-memory `Channel` (`PasswordResetQueue.cs:9-12`), because today a failed send is permanently lost. Left out of the minimal fix to avoid bundling changes.

To confirm the fix manually after applying it (do **not** do this during this read-only task): request one reset link, watch for the absence of the `SMTP email delivery failed` warning, and check the Gmail **Sent** folder.

---

## 6) Anything suspicious noticed but not touched

1. `appsettings.json` has **no `Email` section**; all mail configuration lives in an ignored `.env.local` that is only read in Development. Production silently degrades to `NotConfiguredEmailSender` — a config/deployment trap, not a code bug.
2. `appsettings.json` also contains a literal DB password in `ConnectionStrings:DefaultConnection` (working-tree modification). I did not print or change it; secrets should stay out of tracked files.
3. `.env.local` was modified today (2026-12-14 11:05) while `docs/audits/feature-verification-2026-12-05.md:12` says the Email keys were empty then — the audit is stale and the new keys appear untested.
4. Inconsistent fake-sender handling: `RegistrationVerificationDelivery.cs:30` and `EmailChangeEmail.SendCodeAsync` (`:11-12`) refuse to "send" through a fake sender, but `PasswordResetDelivery` and `EmailChangeEmail.SendNotificationAsync` have no such guard — they report success through a no-op.
5. Logging deliberately drops exception messages/stacks everywhere (tests assert this). Diagnosis depends on exception **type** alone; consider a dev-only opt-in verbose mode.
6. No retry/outbox: the in-memory channel (`PasswordResetQueue.cs:9-12`) loses queued jobs on restart, and failed sends are never retried.
7. `PasswordResetRateLimiter` is a single singleton shared by password reset **and** verification resend (`Program.cs:42-44`, `PasswordResetRegistration.cs:23`) — one flow can exhaust the other's per-IP budget; and Blazor circuits can fall back to the shared `"unknown"` IP.
8. `Program.cs:141-151` never sets `SignIn.RequireConfirmedAccount`, but `AuthService.cs:86-88` enforces confirmation manually — two sources of truth for the same policy.
9. `AdminUserService.ResetPasswordAsync` generates a reset token (`:100`) but never emails it, returning a temporary password to the admin (`:132`) — likely surprising if an admin expected an emailed link.
10. `AccountService.ExistingAccountResponseAsync:154` sends an unsolicited "account already exists" email on every duplicate registration; combined with the neutral response this is a deliberate anti-enumeration trade-off, worth knowing when reading mail logs.
11. `PublicBaseUrlProvider` ignores the request origin whenever `App:BaseUrl` is configured (`PublicBaseUrlProvider.cs:9-13`) — a wrong `App__BaseUrl` silently produces bad links or no link at all.
