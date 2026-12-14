# Task 5 — Duplicate registration now returns a validation error

Date: 2026-12-14 · Repo: `HotJob` · Project: `hotjob` (net10.0, Blazor Server + ASP.NET Core Identity, MySQL)

## What changed

Registering with an email that already exists no longer returns the generic
"accepted" response and no longer sends the "account already exists" email.
It returns a normal validation failure, displayed the same way as every other
register validation error (e.g. a weak password).

Service result shape: `ServiceResult<RegisteredAccountResponse>.Fail(ServiceErrorType.Validation, "This email is already in use.")`

API (`POST /api/account/register`): `Validation` is mapped by
`AccountController.MapError` to `400 Bad Request` with body `["This email is already in use."]`
(same body shape as the existing invalid-password/invalid-email errors).

Blazor (`/register`): `RegisterPage.SubmitAsync` already does
`message = string.Join(" ", result.Errors)`, so the message appears in
`<div class="form-message error" role="alert">` (RegisterPage.razor:53), below the
submit button — exactly where the invalid-password validation error appears.

### Exact user-facing message

```
This email is already in use.
```

## Code changes

`hotjob/Services/Account/AccountService.cs`
- Pre-check `FindByEmailAsync` now returns `DuplicateEmailFailure()` instead of the
  anti-enumeration `ExistingAccountResponseAsync(...)`.
- `UserManager.CreateAsync` failure with `DuplicateUserName`/`DuplicateEmail`
  (race between the pre-check and the insert) returns the same failure, without
  the extra existence lookup.
- `DbUpdateException` + unique-constraint violation + the email now exists
  (concurrent registration committed during our transaction) returns the same
  failure. A unique violation without a matching user (e.g. duplicate company
  name) still returns the existing `Conflict` response — unchanged.
- Deleted `ExistingAccountResponseAsync` (dummy PBKDF2 hash, generic response
  builder, existing-account email) and the now-unused `IEmailSender` constructor
  parameter and `hotjob.Services.Email` using. No email is sent on the duplicate
  path at all; nothing else used that parameter.
- Refreshed two comments that referenced the removed "duplicate path" response.

`hotjob/Tests/hotjob.Tests/RegisterTests/RegisterCandidateTests.cs`
- Duplicate-email tests now assert: `Success == false`, `ErrorType == Validation`,
  exact error message, no `Data`, one user only, existing candidate/employer/company
  rows unchanged.
- Replaced the dummy-hash timing test (deleted `CountingPasswordHasher`) with
  `Register_IdentityReportsDuplicateOnCreate_ReturnsDuplicateEmailError`, which
  simulates Identity returning `DuplicateEmail` from `CreateAsync`
  (`DuplicateOnCreateUserManager`, a real `UserManager<ApplicationUser>` subclass
  resolved from the fixture's services).
- Race test (`Register_UniqueViolationAfterCreate_RivalCommittedOnRollback_...`)
  now expects the duplicate-email validation error, the rival row to survive
  unchanged, and no candidate row.

`hotjob/Tests/hotjob.Tests/EmailVerificationTests/VerificationDeliveryTests.cs`
- Added `DuplicateRegistrationReturnsValidationErrorAndSendsNoEmail`: first
  registration sends one verification email; duplicate registration fails with the
  same message, sends zero emails, and leaves the original candidate unchanged.

## Test commands and results (Release configuration)

```
dotnet build hotjob/Tests/hotjob.Tests/hotjob.Tests.csproj -c Release
    -> 0 errors, 45 warnings (all pre-existing analyzers)

dotnet test hotjob/Tests/hotjob.Tests/hotjob.Tests.csproj -c Release --no-build \
  --filter "FullyQualifiedName~hotjob.Tests.RegisterTests|FullyQualifiedName~hotjob.Tests.EmailVerificationTests"
    -> Passed: 61, Failed: 0, Skipped: 0, Total: 61

dotnet test hotjob/Tests/hotjob.Tests/hotjob.Tests.csproj -c Release --no-build \
  --filter "FullyQualifiedName~Account|FullyQualifiedName~Register|FullyQualifiedName~Email|FullyQualifiedName~Verification|FullyQualifiedName~Auth|FullyQualifiedName~Profile"
    -> Passed: 500, Failed: 3, Skipped: 0, Total: 503
       (3 failures are pre-existing and unrelated: AdminAuditFixesTests stale admin page copy,
        WrongRoleCopyTests stale admin-dashboard copy, EmployerJobCrudTests decimal/culture parsing)

dotnet test hotjob/Tests/hotjob.Tests/hotjob.Tests.csproj -c Release --no-build   (full suite)
    -> Passed: 2155, Failed: 62, Skipped: 0, Total: 2217
       All 62 failures are the pre-existing categories (EntitlementQuota/Billing,
       EmployerJobCrud/JobReReview/JobAlert/ML decimal+culture, stale admin/auth copy,
       TrackedSecretsTests). No Account/Register/Email/Verification test fails.
```

New/renamed duplicate tests all pass:
- `RegisterCandidate_DuplicateEmail_ReturnsValidationError_AndLeavesExistingUserUnchanged`
- `RegisterCandidate_DuplicateEmail_DifferentCase_ReturnsSameValidationError`
- `RegisterCandidate_DuplicateOfEmployerAccount_ReturnsValidationError_NoCandidateCreated`
- `RegisterEmployerForm_DuplicateOfCandidateAccount_ReturnsValidationError_NoCompanyCreated`
- `RegisterEmployerForm_DuplicateOfEmployerAccount_ReturnsValidationError_NoSecondCompany`
- `Register_UniqueViolationAfterCreate_RivalCommittedOnRollback_ReturnsDuplicateEmailError`
- `Register_IdentityReportsDuplicateOnCreate_ReturnsDuplicateEmailError`
- `DuplicateRegistrationReturnsValidationErrorAndSendsNoEmail`

## Final diff

```diff
diff --git a/hotjob/Services/Account/AccountService.cs b/hotjob/Services/Account/AccountService.cs
index 0e5de8a..82fe8ff 100644
--- a/hotjob/Services/Account/AccountService.cs
+++ b/hotjob/Services/Account/AccountService.cs
@@ -8,7 +8,6 @@ using hotjob.Services.Admin;
 using hotjob.Services.Authentication;
 using hotjob.Services.Common;
 using hotjob.Services.Account.EmailVerification;
-using hotjob.Services.Email;
 using hotjob.Services.Job;
 using hotjob.Services.Notifications;
 using Microsoft.AspNetCore.Identity;
@@ -24,7 +23,6 @@ public sealed class AccountService(
     IAuthService authService,
     ILogger<AccountService> logger,
     RegistrationVerificationDelivery? verificationDelivery = null,
-    IEmailSender? emailSender = null,
     TimeProvider? timeProvider = null,
     INotificationBroadcaster? broadcaster = null) : IAccountService
 {
@@ -38,11 +36,9 @@ public sealed class AccountService(
             return ServiceResult<RegisteredAccountResponse>.Fail(ServiceErrorType.Validation, validationErrors);
         }
 
-        if (await userManager.FindByEmailAsync(request.Email.Trim()) is { } existingUser)
+        if (await userManager.FindByEmailAsync(request.Email.Trim()) is not null)
         {
-            // Generic accepted response: no enumeration oracle. The existing
-            // address gets a sign-in notice instead.
-            return await ExistingAccountResponseAsync(existingUser, request, cancellationToken);
+            return DuplicateEmailFailure();
         }
 
         await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
@@ -60,10 +56,9 @@ public sealed class AccountService(
             if (!createResult.Succeeded)
             {
                 await transaction.RollbackAsync(CancellationToken.None);
-                if (createResult.Errors.Any(error => error.Code is "DuplicateUserName" or "DuplicateEmail")
-                    && await userManager.FindByEmailAsync(request.Email.Trim()) is { } racedUser)
+                if (createResult.Errors.Any(error => error.Code is "DuplicateUserName" or "DuplicateEmail"))
                 {
-                    return await ExistingAccountResponseAsync(racedUser, request, cancellationToken);
+                    return DuplicateEmailFailure();
                 }
                 return IdentityFailure(createResult);
             }
@@ -109,10 +104,8 @@ public sealed class AccountService(
 
             var sent = verificationDelivery is not null &&
                 await verificationDelivery.SendAsync(user.Id, CancellationToken.None);
-            // CompanyProfileId is suppressed on both paths: a fresh registration
-            // returns null exactly like the duplicate path, so the field
-            // cannot distinguish registered from unregistered emails. Callers
-            // get the real id from the profile after sign-in.
+            // CompanyProfileId is suppressed: callers get the real id from the
+            // profile after sign-in.
             return ServiceResult<RegisteredAccountResponse>.Ok(
                 ToResponse(user, request.AccountType == AccountType.Employer, null)
                     with { VerificationEmailSent = sent });
@@ -122,12 +115,11 @@ public sealed class AccountService(
             await transaction.RollbackAsync(cancellationToken);
             logger.LogWarning(exception, "Registration database conflict for {Email}.", request.Email);
             // A concurrent registration of this email may have committed while
-            // this transaction ran: answer exactly like the sequential duplicate
-            // path, or the Conflict below leaks that the email exists.
+            // this transaction ran: answer like the sequential duplicate path.
             if (IsUniqueConstraintViolation(exception)
-                && await userManager.FindByEmailAsync(request.Email.Trim()) is { } racedUser)
+                && await userManager.FindByEmailAsync(request.Email.Trim()) is not null)
             {
-                return await ExistingAccountResponseAsync(racedUser, request, cancellationToken);
+                return DuplicateEmailFailure();
             }
 
             return ServiceResult<RegisteredAccountResponse>.Fail(
@@ -144,45 +136,10 @@ public sealed class AccountService(
         }
     }
 
-    private async Task<ServiceResult<RegisteredAccountResponse>> ExistingAccountResponseAsync(
-        ApplicationUser existingUser, RegisterAccountRequest request, CancellationToken cancellationToken)
-    {
-        // One dummy PBKDF2 hash, matching the fresh CreateAsync cost, so the
-        // duplicate path is timing-indistinguishable from a fresh registration.
-        (userManager.PasswordHasher ?? new PasswordHasher<ApplicationUser>())
-            .HashPassword(new ApplicationUser(), request.Password);
-        var sent = false;
-        if (emailSender is not null && !string.IsNullOrWhiteSpace(existingUser.Email))
-        {
-            try
-            {
-                await emailSender.SendAsync(existingUser.Email,
-                    "Your HotJob account",
-                    "<p>An account with this email address already exists. "
-                    + "Sign in, or reset your password if you have forgotten it.</p>", cancellationToken);
-                sent = true;
-            }
-            catch (OperationCanceledException) { throw; }
-            catch (Exception exception)
-            {
-                logger.LogWarning("Existing-account notice delivery failed ({FailureType}).", exception.GetType().Name);
-            }
-        }
+    private const string DuplicateEmailMessage = "This email is already in use.";
 
-        // Built from the request only: never expose the existing account's id,
-        // profile type or company to an unauthenticated caller. The UserId is a
-        // fresh random Guid so it is format-indistinguishable from a real one.
-        var response = new RegisteredAccountResponse(
-            Guid.NewGuid().ToString(),
-            request.Email.Trim(),
-            request.AccountType == AccountType.Candidate,
-            request.AccountType == AccountType.Employer,
-            null)
-        {
-            VerificationEmailSent = sent
-        };
-        return ServiceResult<RegisteredAccountResponse>.Ok(response);
-    }
+    private static ServiceResult<RegisteredAccountResponse> DuplicateEmailFailure() =>
+        ServiceResult<RegisteredAccountResponse>.Fail(ServiceErrorType.Validation, DuplicateEmailMessage);
 
     public async Task<ServiceResult<ProfileResponse>> GetProfileAsync(
         string userId,
diff --git a/hotjob/Tests/hotjob.Tests/EmailVerificationTests/VerificationDeliveryTests.cs b/hotjob/Tests/hotjob.Tests/EmailVerificationTests/VerificationDeliveryTests.cs
index 9d97c6e..df3dcf4 100644
--- a/hotjob/Tests/hotjob.Tests/EmailVerificationTests/VerificationDeliveryTests.cs
+++ b/hotjob/Tests/hotjob.Tests/EmailVerificationTests/VerificationDeliveryTests.cs
@@ -2,8 +2,10 @@ using hotjob.Services.Account.EmailVerification;
 using hotjob.Services.Account;
 using hotjob.DTOs.Authentication;
 using hotjob.Services.Account.PasswordRecovery;
+using hotjob.Services.Common;
 using hotjob.Tests.PasswordRecoveryTests;
 using hotjob.Tests.Support;
+using Microsoft.EntityFrameworkCore;
 using Microsoft.Extensions.Configuration;
 using Microsoft.Extensions.Logging.Abstractions;
 using Microsoft.Extensions.Options;
@@ -38,6 +40,42 @@ public sealed class VerificationDeliveryTests
         Assert.Single(sender.Messages);
     }
 
+    [Fact]
+    public async Task DuplicateRegistrationReturnsValidationErrorAndSendsNoEmail()
+    {
+        await using var fx = await TestFixture.CreateAsync();
+        var sender = new FakeEmailSender();
+        var config = new ConfigurationBuilder().AddInMemoryCollection(
+            new Dictionary<string, string?> { ["App:BaseUrl"] = "https://example.test/" }).Build();
+        var delivery = new RegistrationVerificationDelivery(fx.UserManager, sender, PublicBaseUrlTests.Create(config["App:BaseUrl"]),
+            Options.Create(new PasswordResetOptions()), NullLogger<RegistrationVerificationDelivery>.Instance);
+        var service = new AccountService(fx.UserManager, fx.RoleManager, fx.Db, fx.AuthService,
+            NullLogger<AccountService>.Instance, delivery);
+
+        var first = await service.RegisterAsync(new RegisterAccountRequest
+        {
+            Email = "dup-mail@example.test", Password = "Str0ng!Pass1", FullName = "First Person",
+            AccountType = AccountType.Candidate
+        });
+        Assert.True(first.Success, string.Join("; ", first.Errors));
+        Assert.Single(sender.Messages);
+        sender.Messages.Clear();
+
+        var duplicate = await service.RegisterAsync(new RegisterAccountRequest
+        {
+            Email = "dup-mail@example.test", Password = "Str0ng!Pass1", FullName = "Second Person",
+            AccountType = AccountType.Candidate
+        });
+
+        Assert.False(duplicate.Success);
+        Assert.Equal(ServiceErrorType.Validation, duplicate.ErrorType);
+        Assert.Equal(["This email is already in use."], duplicate.Errors);
+        Assert.Null(duplicate.Data);
+        Assert.Empty(sender.Messages);
+        Assert.Equal(1, await fx.Db.Users.CountAsync());
+        Assert.Equal("First Person", (await fx.Db.Candidates.SingleAsync()).FullName);
+    }
+
     [Fact]
     public async Task RegistrationSurvivesDeliveryFailureAndReportsNoEmailSent()
     {
diff --git a/hotjob/Tests/hotjob.Tests/RegisterTests/RegisterCandidateTests.cs b/hotjob/Tests/hotjob.Tests/RegisterTests/RegisterCandidateTests.cs
index bcc20fb..c953cd1 100644
--- a/hotjob/Tests/hotjob.Tests/RegisterTests/RegisterCandidateTests.cs
+++ b/hotjob/Tests/hotjob.Tests/RegisterTests/RegisterCandidateTests.cs
@@ -1,6 +1,7 @@
 using hotjob.Data;
 using hotjob.DTOs.Authentication;
 using hotjob.Models.Users;
+using hotjob.Services.Account;
 using hotjob.Services.Common;
 using System.Data.Common;
 using hotjob.Tests.Support;
@@ -8,6 +9,9 @@ using Microsoft.AspNetCore.Identity;
 using Microsoft.EntityFrameworkCore;
 using Microsoft.EntityFrameworkCore.Diagnostics;
 using Microsoft.Extensions.DependencyInjection;
+using Microsoft.Extensions.Logging;
+using Microsoft.Extensions.Logging.Abstractions;
+using Microsoft.Extensions.Options;
 
 namespace hotjob.Tests;
 
@@ -65,26 +69,28 @@ public sealed class RegisterCandidateTests
     }
 
     [Fact]
-    public async Task RegisterCandidate_DuplicateEmail_ReturnsGenericAccepted()
+    public async Task RegisterCandidate_DuplicateEmail_ReturnsValidationError_AndLeavesExistingUserUnchanged()
     {
         await using var fx = await TestFixture.CreateAsync();
         var first = await fx.Service.RegisterAsync(ValidCandidate("dup@example.com"));
         Assert.True(first.Success);
 
-        var second = await fx.Service.RegisterAsync(ValidCandidate("dup@example.com"));
+        var duplicate = ValidCandidate("dup@example.com");
+        duplicate.Password = "Str0ng!Pass2";
+        duplicate.FullName = "Impostor Name";
+        var second = await fx.Service.RegisterAsync(duplicate);
 
-        // Indistinguishable from a fresh acceptance: no enumeration oracle.
-        Assert.True(second.Success, string.Join("; ", second.Errors));
-        Assert.Equal(first.Data!.Email, second.Data!.Email);
-        Assert.Equal(first.Data.HasCandidateProfile, second.Data.HasCandidateProfile);
-        Assert.Equal(first.Data.HasEmployerProfile, second.Data.HasEmployerProfile);
-        Assert.Empty(second.Errors);
+        Assert.False(second.Success);
+        Assert.Equal(ServiceErrorType.Validation, second.ErrorType);
+        Assert.Equal(["This email is already in use."], second.Errors);
+        Assert.Null(second.Data);
         Assert.Equal(1, await fx.Db.Users.CountAsync(u => u.Email == "dup@example.com"));
         Assert.Equal(1, await fx.Db.Candidates.CountAsync());
+        Assert.Equal("Test Candidate", (await fx.Db.Candidates.SingleAsync()).FullName);
     }
 
     [Fact]
-    public async Task RegisterCandidate_DuplicateEmail_DifferentCase_ReturnsGenericAccepted()
+    public async Task RegisterCandidate_DuplicateEmail_DifferentCase_ReturnsSameValidationError()
     {
         await using var fx = await TestFixture.CreateAsync();
         var first = await fx.Service.RegisterAsync(ValidCandidate("Case@Test.com"));
@@ -92,12 +98,14 @@ public sealed class RegisterCandidateTests
 
         var second = await fx.Service.RegisterAsync(ValidCandidate("case@test.com"));
 
-        Assert.True(second.Success, string.Join("; ", second.Errors));
+        Assert.False(second.Success);
+        Assert.Equal(ServiceErrorType.Validation, second.ErrorType);
+        Assert.Equal(["This email is already in use."], second.Errors);
         Assert.Equal(1, await fx.Db.Users.CountAsync());
     }
 
     [Fact]
-    public async Task RegisterCandidate_DuplicateOfEmployerAccount_LeaksNothingFromExistingRow()
+    public async Task RegisterCandidate_DuplicateOfEmployerAccount_ReturnsValidationError_NoCandidateCreated()
     {
         await using var fx = await TestFixture.CreateAsync();
         var employer = await fx.Service.RegisterAsync(new RegisterAccountRequest
@@ -112,16 +120,20 @@ public sealed class RegisterCandidateTests
 
         var second = await fx.Service.RegisterAsync(ValidCandidate("boss-dup@example.com"));
 
-        Assert.True(second.Success, string.Join("; ", second.Errors));
-        Assert.True(Guid.TryParse(second.Data!.UserId, out _), $"UserId should be Guid-formatted, got '{second.Data.UserId}'");
-        Assert.Equal("boss-dup@example.com", second.Data.Email);
-        Assert.True(second.Data.HasCandidateProfile);
-        Assert.False(second.Data.HasEmployerProfile);
-        Assert.Null(second.Data.CompanyProfileId);
+        Assert.False(second.Success);
+        Assert.Equal(ServiceErrorType.Validation, second.ErrorType);
+        Assert.Equal(["This email is already in use."], second.Errors);
+        Assert.Null(second.Data);
+        Assert.Equal(1, await fx.Db.Users.CountAsync());
+        Assert.Equal(0, await fx.Db.Candidates.CountAsync());
+        Assert.Equal(1, await fx.Db.Employers.CountAsync());
+        Assert.Equal(1, await fx.Db.CompanyProfiles.CountAsync());
+        Assert.Equal("Boss Dup Co", (await fx.Db.CompanyProfiles.SingleAsync()).CompanyName);
+        Assert.Equal("Boss Person", (await fx.Db.Employers.SingleAsync()).FullName);
     }
 
     [Fact]
-    public async Task RegisterEmployerForm_DuplicateOfCandidateAccount_LeaksNothing()
+    public async Task RegisterEmployerForm_DuplicateOfCandidateAccount_ReturnsValidationError_NoCompanyCreated()
     {
         await using var fx = await TestFixture.CreateAsync();
         var first = await fx.Service.RegisterAsync(ValidCandidate("cand-boss@example.com"));
@@ -136,19 +148,18 @@ public sealed class RegisterCandidateTests
             CompanyName = "Sneaky Co"
         });
 
-        Assert.True(second.Success, string.Join("; ", second.Errors));
-        Assert.True(Guid.TryParse(second.Data!.UserId, out _), $"UserId should be Guid-formatted, got '{second.Data.UserId}'");
-        Assert.Equal("cand-boss@example.com", second.Data.Email);
-        Assert.False(second.Data.HasCandidateProfile);
-        Assert.True(second.Data.HasEmployerProfile);
-        Assert.Null(second.Data.CompanyProfileId);
+        Assert.False(second.Success);
+        Assert.Equal(ServiceErrorType.Validation, second.ErrorType);
+        Assert.Equal(["This email is already in use."], second.Errors);
+        Assert.Null(second.Data);
         Assert.Equal(1, await fx.Db.Users.CountAsync());
         Assert.Equal(0, await fx.Db.Employers.CountAsync());
         Assert.Equal(0, await fx.Db.CompanyProfiles.CountAsync());
+        Assert.Equal("Test Candidate", (await fx.Db.Candidates.SingleAsync()).FullName);
     }
 
     [Fact]
-    public async Task RegisterEmployerForm_DuplicateOfEmployerAccount_MatchesFreshShape()
+    public async Task RegisterEmployerForm_DuplicateOfEmployerAccount_ReturnsValidationError_NoSecondCompany()
     {
         await using var fx = await TestFixture.CreateAsync();
         var fresh = await fx.Service.RegisterAsync(new RegisterAccountRequest
@@ -163,6 +174,9 @@ public sealed class RegisterCandidateTests
         // Fresh response suppresses CompanyProfileId too (see AccountService).
         Assert.Null(fresh.Data!.CompanyProfileId);
 
+        var companyId = (await fx.Db.CompanyProfiles
+            .SingleAsync(c => c.CompanyName == "Boss Shaped Co")).Id;
+
         var dupNewCompany = await fx.Service.RegisterAsync(new RegisterAccountRequest
         {
             Email = "boss-shaped@example.com",
@@ -171,16 +185,11 @@ public sealed class RegisterCandidateTests
             AccountType = AccountType.Employer,
             CompanyName = "Another Co"
         });
-        Assert.True(dupNewCompany.Success, string.Join("; ", dupNewCompany.Errors));
-        Assert.True(Guid.TryParse(dupNewCompany.Data!.UserId, out _));
-        Assert.Equal(fresh.Data.Email, dupNewCompany.Data.Email);
-        Assert.Equal(fresh.Data.HasCandidateProfile, dupNewCompany.Data.HasCandidateProfile);
-        Assert.Equal(fresh.Data.HasEmployerProfile, dupNewCompany.Data.HasEmployerProfile);
-        Assert.Equal(fresh.Data.CompanyProfileId, dupNewCompany.Data.CompanyProfileId);
-        Assert.Equal(fresh.Data.VerificationEmailSent, dupNewCompany.Data.VerificationEmailSent);
+        Assert.False(dupNewCompany.Success);
+        Assert.Equal(ServiceErrorType.Validation, dupNewCompany.ErrorType);
+        Assert.Equal(["This email is already in use."], dupNewCompany.Errors);
+        Assert.Null(dupNewCompany.Data);
 
-        var companyId = (await fx.Db.CompanyProfiles
-            .SingleAsync(c => c.CompanyName == "Boss Shaped Co")).Id;
         var dupJoin = await fx.Service.RegisterAsync(new RegisterAccountRequest
         {
             Email = "boss-shaped@example.com",
@@ -189,57 +198,20 @@ public sealed class RegisterCandidateTests
             AccountType = AccountType.Employer,
             CompanyProfileId = companyId
         });
-        Assert.True(dupJoin.Success, string.Join("; ", dupJoin.Errors));
-        Assert.Equal(fresh.Data.Email, dupJoin.Data!.Email);
-        Assert.Equal(fresh.Data.HasEmployerProfile, dupJoin.Data.HasEmployerProfile);
-        Assert.Equal(fresh.Data.CompanyProfileId, dupJoin.Data.CompanyProfileId);
+        Assert.False(dupJoin.Success);
+        Assert.Equal(ServiceErrorType.Validation, dupJoin.ErrorType);
+        Assert.Equal(["This email is already in use."], dupJoin.Errors);
+        Assert.Null(dupJoin.Data);
 
         Assert.Equal(1, await fx.Db.Users.CountAsync());
         Assert.Equal(1, await fx.Db.Employers.CountAsync());
         Assert.Equal(1, await fx.Db.CompanyProfiles.CountAsync());
-    }
-
-    [Fact]
-    public async Task Register_Duplicate_RunsOneDummyHash_AndMatchesFreshShape()
-    {
-        await using var fx = await TestFixture.CreateAsync();
-        var first = await fx.Service.RegisterAsync(ValidCandidate("timing@example.com"));
-        Assert.True(first.Success, string.Join("; ", first.Errors));
-
-        var counting = new CountingPasswordHasher();
-        fx.UserManager.PasswordHasher = counting;
-
-        var second = await fx.Service.RegisterAsync(ValidCandidate("timing@example.com"));
-
-        Assert.True(second.Success, string.Join("; ", second.Errors));
-        // Exactly one PBKDF2 hash on the duplicate path, like fresh CreateAsync.
-        Assert.Equal(1, counting.HashCount);
-        Assert.Equal(0, counting.VerifyCount);
-        Assert.True(Guid.TryParse(second.Data!.UserId, out _));
-        Assert.Equal(first.Data!.Email, second.Data!.Email);
-        Assert.Equal(first.Data.HasCandidateProfile, second.Data.HasCandidateProfile);
-        Assert.Equal(first.Data.HasEmployerProfile, second.Data.HasEmployerProfile);
-        Assert.Equal(first.Data.CompanyProfileId, second.Data.CompanyProfileId);
-        Assert.Equal(first.Data.VerificationEmailSent, second.Data.VerificationEmailSent);
-
-        counting.HashCount = 0;
-        var employerForm = await fx.Service.RegisterAsync(new RegisterAccountRequest
-        {
-            Email = "timing@example.com",
-            Password = "Str0ng!Pass1",
-            FullName = "Boss Person",
-            AccountType = AccountType.Employer,
-            CompanyName = "Timing Co"
-        });
-        Assert.True(employerForm.Success, string.Join("; ", employerForm.Errors));
-        Assert.Equal(1, counting.HashCount);
-        Assert.True(employerForm.Data!.HasEmployerProfile);
-        Assert.Null(employerForm.Data.CompanyProfileId);
+        Assert.Equal("Boss Shaped Co", (await fx.Db.CompanyProfiles.SingleAsync()).CompanyName);
     }
 
 
     [Fact]
-    public async Task Register_UniqueViolationAfterCreate_RivalCommittedOnRollback_ReturnsGenericAccepted()
+    public async Task Register_UniqueViolationAfterCreate_RivalCommittedOnRollback_ReturnsDuplicateEmailError()
     {
         var connectionString = $"Data Source=register-race-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
         await using var winnerFx = await TestFixture.CreateAsync(sqliteConnectionString: connectionString);
@@ -269,45 +241,64 @@ public sealed class RegisterCandidateTests
 
         Assert.Equal(1, throwOnSave.Runs);
         Assert.NotNull(rival);
-        Assert.True(result.Success, string.Join("; ", result.Errors));
-        Assert.NotEqual(ServiceErrorType.Conflict, result.ErrorType);
-        Assert.True(Guid.TryParse(result.Data!.UserId, out _),
-            $"UserId should be Guid-formatted, got '{result.Data.UserId}'");
-        Assert.NotEqual(rival!.Id, result.Data.UserId);
-        Assert.Equal("race@example.com", result.Data.Email);
-        Assert.True(result.Data.HasCandidateProfile);
-        Assert.False(result.Data.HasEmployerProfile);
-        Assert.Null(result.Data.CompanyProfileId);
+        Assert.False(result.Success);
+        Assert.Equal(ServiceErrorType.Validation, result.ErrorType);
+        Assert.Equal(["This email is already in use."], result.Errors);
+        Assert.Null(result.Data);
 
-        // Indistinguishable from the sequential duplicate path.
+        // Same answer as the sequential duplicate path.
         var sequential = await racingFx.Service.RegisterAsync(ValidCandidate("race@example.com"));
-        Assert.True(sequential.Success, string.Join("; ", sequential.Errors));
-        Assert.Equal(sequential.Data!.Email, result.Data.Email);
-        Assert.Equal(sequential.Data.HasCandidateProfile, result.Data.HasCandidateProfile);
-        Assert.Equal(sequential.Data.HasEmployerProfile, result.Data.HasEmployerProfile);
-        Assert.Equal(sequential.Data.CompanyProfileId, result.Data.CompanyProfileId);
-        Assert.Equal(sequential.Data.VerificationEmailSent, result.Data.VerificationEmailSent);
-        Assert.NotEqual(sequential.Data.UserId, result.Data.UserId);
-
+        Assert.False(sequential.Success);
+        Assert.Equal(result.ErrorType, sequential.ErrorType);
+        Assert.Equal(result.Errors, sequential.Errors);
+        Assert.Null(sequential.Data);
+
+        var stored = await racingFx.UserManager.FindByEmailAsync("race@example.com");
+        Assert.NotNull(stored);
+        Assert.Equal(rival!.Id, stored!.Id);
         Assert.Equal(1, await racingFx.Db.Users.CountAsync(user => user.Email == "race@example.com"));
         Assert.Equal(0, await racingFx.Db.Candidates.CountAsync());
     }
 
-    private sealed class CountingPasswordHasher : IPasswordHasher<ApplicationUser>
+    [Fact]
+    public async Task Register_IdentityReportsDuplicateOnCreate_ReturnsDuplicateEmailError()
+    {
+        await using var fx = await TestFixture.CreateAsync();
+        var userManager = ActivatorUtilities.CreateInstance<DuplicateOnCreateUserManager>(fx.Services);
+        var service = new AccountService(userManager, fx.RoleManager, fx.Db, fx.AuthService,
+            NullLogger<AccountService>.Instance);
+
+        var result = await service.RegisterAsync(ValidCandidate("raced@example.com"));
+
+        Assert.False(result.Success);
+        Assert.Equal(ServiceErrorType.Validation, result.ErrorType);
+        Assert.Equal(["This email is already in use."], result.Errors);
+        Assert.Null(result.Data);
+        Assert.Equal(0, await fx.Db.Users.CountAsync());
+        Assert.Equal(0, await fx.Db.Candidates.CountAsync());
+    }
+
+    /// <summary>Mimics a concurrent registration between the check and CreateAsync.</summary>
+    private sealed class DuplicateOnCreateUserManager(
+        IUserStore<ApplicationUser> store,
+        IOptions<IdentityOptions> optionsAccessor,
+        IPasswordHasher<ApplicationUser> passwordHasher,
+        IEnumerable<IUserValidator<ApplicationUser>> userValidators,
+        IEnumerable<IPasswordValidator<ApplicationUser>> passwordValidators,
+        ILookupNormalizer keyNormalizer,
+        IdentityErrorDescriber errors,
+        IServiceProvider services,
+        ILogger<UserManager<ApplicationUser>> logger)
+        : UserManager<ApplicationUser>(
+            store, optionsAccessor, passwordHasher, userValidators, passwordValidators,
+            keyNormalizer, errors, services, logger)
     {
-        private readonly IPasswordHasher<ApplicationUser> inner = new PasswordHasher<ApplicationUser>();
-        public int HashCount;
-        public int VerifyCount;
-        public string HashPassword(ApplicationUser user, string password)
-        {
-            HashCount++;
-            return inner.HashPassword(user, password);
-        }
-        public PasswordVerificationResult VerifyHashedPassword(ApplicationUser user, string hashedPassword, string providedPassword)
-        {
-            VerifyCount++;
-            return inner.VerifyHashedPassword(user, hashedPassword, providedPassword);
-        }
+        public override Task<IdentityResult> CreateAsync(ApplicationUser user, string password) =>
+            Task.FromResult(IdentityResult.Failed(new IdentityError
+            {
+                Code = "DuplicateEmail",
+                Description = "Email 'raced@example.com' is already taken."
+            }));
     }
 
     /// <summary>Throws once, on the first save carrying an Added Candidate (after CreateAsync succeeded).</summary>
```

## Suspicious / noticed but not touched

- `IdentityFailure(...)` still maps `DuplicateUserName`/`DuplicateEmail` to
  `Conflict`. That branch is now unreachable for register email duplicates (they are
  handled before it) but it is also used for role-assignment failures, so it was left
  as is.
- `AccountController.Register` XML docs list `400`/`409` responses; the duplicate-email
  case is a 400 and the docs were not reworded (behaviour unchanged, text-only).
- Working tree already had unrelated modifications before this task:
  `hotjob/Migrations/20261213170547_ConsolidatedAuditFixes.cs` (trigger/PREPARE fix from
  the previous task, not committed) and untracked `docs/AI/task-4-result.md`. Not touched.
  An unrelated untracked `docs/AI/task-5-seed-reviews.md` (SQL seed notes for `/admin/reviews`,
  written by another process) also appeared during this task; not touched.
- `hotjob/appsettings.json` shows modified in git status from earlier work; not touched
  and no secret values were read or printed.
- Anti-enumeration copy/tests for forgot-password and resend-verification remain unchanged
  by design (out of scope).
