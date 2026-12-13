# Admin Console Shell Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Give Admin accounts a dedicated, management-only navigation and layout, and apply focused accessibility/UX polish across the eight admin pages.

**Architecture:** Add `AdminLayout` + `AdminNav` in `Components/Layout`, opted into per page with `@layout Layout.AdminLayout`. Remove the Admin block from the shared `NavMenu` so admins no longer get job-board links. All new styles live in a namespaced `AdminConsole.css` loaded before the final `Theme.css` layer. No service, role, auth, or EF changes.

**Tech Stack:** ASP.NET Core 10 Blazor Interactive Server, Razor components, plain CSS with existing `--hj-*` tokens, xUnit with the existing `AuthUiTestContext` static-render harness.

**Spec:** `docs/superpowers/specs/2026-11-28-admin-console-shell-design.md`

## Global Constraints

- Build gate: `dotnet build HotJob/hotjob/hotjob.csproj -nologo -v q`
- Test gate: `dotnet test HotJob/hotjob/Tests/hotjob.Tests -nologo -v q`
- Test suite is SQLite-only, fresh fixture per test, `FakeTimeProvider`/fixed dates, `NullLogger<T>`, no HTTP loopback; follow `hotjob/Tests/AGENTS.md`.
- Build is the typecheck gate; no lint/format tool is configured.
- Use the registered `TimeProvider` for "now" in business logic; never `DateTime.UtcNow` there.
- EF queries must translate on both SQLite and MySQL/Pomelo.
- Sequential awaits only; never `Task.WhenAll` over calls sharing the scoped `DbContext`.
- Blazor pages use `@rendermode InteractiveServer` and call services directly through DI.
- Keep secrets in `.env.local`/user-secrets, never `appsettings.json`.
- Do not hand-edit generated migrations or `ApplicationDbContextModelSnapshot.cs`.
- Admin billing UI lives at `/admin/payments` and `/admin/plans`.
- New CSS: every selector prefixed `admin-` or scoped under `.admin-shell`, use existing `--hj-*` tokens, add a `prefers-reduced-motion` reset, load `css/AdminConsole.css` **before** `css/Theme.css` in `App.razor`.
- `NavMenu.razor` changes only by deleting its `<AuthorizeView Roles="Admin">` block; its sign-out methods and markup stay intact.

## Review Focus

- **Fresh circuit with a valid admin cookie but empty `AuthSession`** — the console must bootstrap via `hotjobAuth.me` rather than flash the anonymous/access-denied state. Pinned by the bootstrap test in Task 2.
- **Admin role must never see public/candidate/employer links** — removing the Admin block from `NavMenu` and using a management-only `AdminNav` must leave no Home/Companies/Explore jobs/Become an employer/Applications/My jobs links for an Admin. Pinned by tests in Tasks 2 and 4.
- **Sign-out failure must preserve the session and offer retry** — a 500 or JS failure must not clear tokens or navigate, and must show a full-width `role="alert"` with "Try again". Pinned by the sign-out tests in Task 2.
- **Narrow screens must not hide table content** — every admin data table needs a keyboard-focusable, labelled horizontal-scroll region (`role="region"`, `tabindex="0"`, `aria-label`) and a visible empty state instead of a blank table. Pinned by source-text assertions in Task 5.
- **Pagination must announce the current page and disable unavailable controls** — the page indicator carries `aria-current="page"` and prev/next keep their disabled states. Pinned by source-text assertions in Task 5.

---

### Task 1: Admin console stylesheet and load order

**Files:**
- Create: `hotjob/wwwroot/css/AdminConsole.css`
- Modify: `hotjob/Components/App.razor`
- Test: `hotjob/Tests/hotjob.Tests/AuthTests/AdminConsoleCssTests.cs`

**Interfaces:**
- Consumes: nothing (first task).
- Produces: CSS classes consumed by Tasks 2–5 — `.admin-shell`, `.admin-sidebar`, `.admin-sidebar-head`, `.admin-sidebar-foot`, `.admin-nav`, `.admin-nav-group-label`, `.admin-nav-link`, `.admin-nav-link.active`, `.admin-nav-toggle`, `.admin-main`, `.admin-content`, `.admin-table-region`, `.admin-empty-row`, `.admin-footer`. All use `--hj-*` tokens.

- [ ] **Step 1: Write failing tests**

Create `AdminConsoleCssTests.cs` with three `[Fact]` methods using `File.ReadAllText` resolved from `AppContext.BaseDirectory` upward to the directory containing `hotjob.slnx` (same helper shape as `AuthNavigationUiTests.ReadSource`):

- `AdminStylesheet_LoadsBeforeTheme` — assert `App.razor` contains `href="css/AdminConsole.css"` and that its index is less than the index of `href="css/Theme.css"`.
- `AdminStyles_AreNamespacedAndUseThemeTokens` — read `AdminConsole.css`; assert it contains `.admin-shell`, `.admin-nav-link.active`, `--hj-`, and `@media (prefers-reduced-motion: reduce)`.
- `AdminTableRegion_IsKeyboardScrollable` — assert `AdminConsole.css` contains `.admin-table-region {` and `overflow-x: auto`.

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test HotJob/hotjob/Tests/hotjob.Tests -nologo -v q --filter "FullyQualifiedName~AdminConsoleCssTests"`
Expected: FAIL (missing CSS file / missing stylesheet link).

- [ ] **Step 3: Add the stylesheet and link**

Create `AdminConsole.css` with rules for every class in the Interfaces block: a two-column `.admin-shell` grid (`.admin-sidebar` + `.admin-main`), a sticky sidebar at `min(100% - 40px, 1460px)`-equivalent max width for content, `.admin-nav-link` with `min-height: 44px`, visible `:hover`/`:focus-visible` using `--hj-*` tokens, and a left accent bar for `.active`. Add a `@media (max-width: 1024px)` block that turns the sidebar into an off-canvas panel toggled by `.admin-nav-toggle`, and a `@media (prefers-reduced-motion: reduce)` block resetting transitions to `none`. Add `<link rel="stylesheet" href="css/AdminConsole.css" />` to `App.razor` immediately before the `Theme.css` link (line 34).

- [ ] **Step 4: Run tests to verify they pass**

Run: `dotnet test HotJob/hotjob/Tests/hotjob.Tests -nologo -v q --filter "FullyQualifiedName~AdminConsoleCssTests"`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add hotjob/wwwroot/css/AdminConsole.css hotjob/Components/App.razor hotjob/Tests/hotjob.Tests/AuthTests/AdminConsoleCssTests.cs
git commit -m "feat: add namespaced admin console stylesheet"
```

---

### Task 2: AdminNav component

**Files:**
- Create: `hotjob/Components/Layout/AdminNav.razor`
- Test: `hotjob/Tests/hotjob.Tests/AuthTests/AdminNavigationUiTests.cs`

**Interfaces:**
- Consumes: CSS classes from Task 1; `AuthApiResult`, `AuthTokens`, `HotJobAuthStateProvider`, `AuthSession`, `AuthUiTestContext`, `AuthNavigation`, `AuthJavaScript` from the existing test support.
- Produces: `AdminNav` component with private members `menuOpen`, `isSigningOut`, `signOutError`; methods `ToggleMenu()`, `CloseMenu()`, `SignOutAsync()`, and `OnAfterRenderAsync(bool firstRender)`. Routes rendered: `admin` (`NavLinkMatch.All`), `admin/accounts`, `admin/companies`, `admin/employers`, `admin/jobs`, `admin/reviews`, `admin/audit-logs`, `admin/model`, plus `href="/"` "Back to site".

- [ ] **Step 1: Write failing tests**

Create `AdminNavigationUiTests.cs` using `AuthUiTestContext.Create(new AuthUiOptions { Roles = ["Admin"], Uri = "http://localhost/admin", JavaScript = ... })`, `await ui.RenderAsync(typeof(AdminNav))`, `await ui.AfterRenderAsync(ui.Single<AdminNav>())`, and `await ui.HtmlAsync()`. Add these `[Fact]` methods:

- `AdminRole_SeesOnlyManagementLinks` — assert HTML contains each of `href="admin"`, `href="admin/accounts"`, `href="admin/companies"`, `href="admin/employers"`, `href="admin/jobs"`, `href="admin/reviews"`, `href="admin/audit-logs"`, `href="admin/model"`; assert it does not contain `href="companies"`, `href="it-jobs"`, `href="become-employer"`, `href="my-applications"`, `href="employer/jobs"`, `Become an employer`.
- `NonAdminRole_DoesNotSeeManagementLinks` — render with `Roles = ["Candidate"]`; assert `href="admin/accounts"`, `href="admin/model"`, and `aria-label="Admin navigation"` are absent.
- `FirstRender_BootstrapsSessionFromMe` — with a JS handler returning a successful `AuthApiResult` whose `Data.Roles` contains `Admin`, assert `ui.JavaScript.SessionChecks == 1` and `ui.Session.IsAuthenticated` is true.
- `FirstRender_OnLoginPage_SkipsMe` — `Uri = "http://localhost/login"`; assert `ui.JavaScript.SessionChecks == 0`.
- `LogoutSuccess_ClearsProviderAndForcesDocumentNavigation` — handler returns `Ok=true, Status=204`; invoke `SignOutAsync`; assert session cleared, `Navigation.Destination == "/"`, `Navigation.ForceLoad` true, `JavaScript.LogoutCalls == 1`.
- `Logout500_PreservesSessionAndShowsRetry` — handler returns `Ok=false, Status=500`; assert session still authenticated, HTML contains `role="alert"` and `Try again`, `Navigation.Destination` null.
- `MenuToggle_ReportsExpandedStateToAssistiveTechnology` — assert `aria-expanded="false"`, invoke `ToggleMenu`, assert `aria-expanded="true"`.

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test HotJob/hotjob/Tests/hotjob.Tests -nologo -v q --filter "FullyQualifiedName~AdminNavigationUiTests"`
Expected: FAIL to compile because `AdminNav` does not exist.

- [ ] **Step 3: Implement `AdminNav.razor`**

Use `@rendermode InteractiveServer`, `@implements IDisposable`, and inject `AuthenticationStateProvider`, `HotJobAuthStateProvider`, `IJSRuntime`, `NavigationManager`. Render a `.admin-sidebar` with `.admin-sidebar-head` (brand mark + "Admin console" eyebrow), an `<AuthorizeView Roles="Admin">` whose `<Authorized>` branch contains the eight `NavLink`s under `<nav class="admin-nav" aria-label="Admin navigation">`, a `.admin-sidebar-foot` with the "Back to site" link, the `.admin-nav-toggle` 44×44px button with `aria-expanded`/`aria-controls`, the avatar/email from `AuthenticationState`, and the sign-out button plus full-width `role="alert"` retry row mirroring `NavMenu` markup.

Implement `OnAfterRenderAsync` to mirror `NavMenu.OnAfterRenderAsync`: return early unless `firstRender`, skip paths starting with `login`/`register` using `NavigationManager.ToBaseRelativePath`, call `hotjobAuth.me`, and on `Ok` call `AuthStateProvider.SignIn(result.ToTokens())`. Catch `JSException`/`InvalidOperationException` only. Implement `SignOutAsync` with the same pending/error/finally logic as `NavMenu` (`hotjobAuth.logout`, treat `Ok || Status == 401` as success, call `AuthStateProvider.SignOut()` and `NavigateTo("/", forceLoad: true)`, otherwise set `signOutError`). Subscribe to `AuthenticationStateChanged` in `OnInitialized` and unsubscribe in `Dispose`.

- [ ] **Step 4: Run tests to verify they pass**

Run: `dotnet test HotJob/hotjob/Tests/hotjob.Tests -nologo -v q --filter "FullyQualifiedName~AdminNavigationUiTests"`
Expected: PASS (7 tests).

- [ ] **Step 5: Commit**

```bash
git add hotjob/Components/Layout/AdminNav.razor hotjob/Tests/hotjob.Tests/AuthTests/AdminNavigationUiTests.cs
git commit -m "feat: add management-only admin navigation"
```

---

### Task 3: AdminLayout and per-page layout opt-in

**Files:**
- Create: `hotjob/Components/Layout/AdminLayout.razor`
- Modify: `hotjob/Components/Pages/Admin/AdminDashboard.razor`, `AdminAccounts.razor`, `AdminCompanies.razor`, `AdminEmployers.razor`, `AdminJobs.razor`, `AdminReviews.razor`, `AdminAuditLogs.razor`, `AdminModel.razor` (add `@layout Layout.AdminLayout` after the `@page` line)
- Test: `hotjob/Tests/hotjob.Tests/AuthTests/AdminLayoutTests.cs`

**Interfaces:**
- Consumes: `AdminNav` from Task 2, CSS classes from Task 1.
- Produces: `AdminLayout` component; each of the eight admin pages renders inside it.

- [ ] **Step 1: Write failing tests**

Create `AdminLayoutTests.cs` with:

- `AdminLayout_HasSkipLinkAndNoJobSeekerFooter` — render `typeof(AdminLayout)` via `AuthUiTestContext` with `Roles = ["Admin"]`, assert HTML contains `class="skip-link"`, `href="#main-content"`, `id="main-content"`, `class="admin-shell"`, and does not contain `class="site-footer"`.
- `EveryAdminPage_OptsIntoAdminLayout` — read the eight Razor files from disk; for each, assert it contains `@layout Layout.AdminLayout` and still contains `@rendermode InteractiveServer` and `Roles="Admin"`.

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test HotJob/hotjob/Tests/hotjob.Tests -nologo -v q --filter "FullyQualifiedName~AdminLayoutTests"`
Expected: FAIL (`AdminLayout` missing / layout directive missing).

- [ ] **Step 3: Implement layout and add directives**

Create `AdminLayout.razor`: `@inherits LayoutComponentBase`, a `.admin-shell` wrapper containing the skip link, `<AdminNav />`, `<main id="main-content" class="admin-main"><div class="admin-content">@Body</div></main>`, a compact `.admin-footer` with copyright, and the same `blazor-error-ui` block as `MainLayout`. Do not render `Footer`. Add `@layout Layout.AdminLayout` to each of the eight admin pages, placed after the existing `@page` directive.

- [ ] **Step 4: Run tests to verify they pass**

Run: `dotnet test HotJob/hotjob/Tests/hotjob.Tests -nologo -v q --filter "FullyQualifiedName~AdminLayoutTests"`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add hotjob/Components/Layout/AdminLayout.razor hotjob/Components/Pages/Admin hotjob/Tests/hotjob.Tests/AuthTests/AdminLayoutTests.cs
git commit -m "feat: wrap admin pages in dedicated layout"
```

---

### Task 4: Remove Admin links from the shared job-seeker nav

**Files:**
- Modify: `hotjob/Components/Layout/NavMenu.razor` (delete lines 65–77 only)
- Test: `hotjob/Tests/hotjob.Tests/AuthTests/AuthNavigationUiTests.cs`

**Interfaces:**
- Consumes: nothing new.
- Produces: `NavMenu` with no Admin `AuthorizeView` block; existing sign-out behavior unchanged.

- [ ] **Step 1: Write failing test**

Add to `AuthNavigationUiTests.cs`:

- `AdminRole_NavMenuDoesNotRenderAdminLinks` — create the context with `Roles = ["Admin"]`, `Uri = "http://localhost/admin"`, render `typeof(NavMenu)`, assert HTML does not contain `href="admin/accounts"`, `href="admin/jobs"`, `nav-link-employer`, or `>Admin<`.

- [ ] **Step 2: Run test to verify it fails**

Run: `dotnet test HotJob/hotjob/Tests/hotjob.Tests -nologo -v q --filter "FullyQualifiedName~AuthNavigationUiTests.AdminRole_NavMenuDoesNotRenderAdminLinks"`
Expected: FAIL (admin links still present).

- [ ] **Step 3: Delete the Admin block**

Remove exactly the `<AuthorizeView Roles="Admin"> … </AuthorizeView>` block (lines 65–77) from `NavMenu.razor`. Do not edit any other line.

- [ ] **Step 4: Run the full auth navigation suite**

Run: `dotnet test HotJob/hotjob/Tests/hotjob.Tests -nologo -v q --filter "FullyQualifiedName~AuthNavigationUiTests"`
Expected: PASS, including all pre-existing sign-out and source-text tests.

- [ ] **Step 5: Commit**

```bash
git add hotjob/Components/Layout/NavMenu.razor hotjob/Tests/hotjob.Tests/AuthTests/AuthNavigationUiTests.cs
git commit -m "feat: remove admin links from job-seeker nav"
```

---

### Task 5: Admin page UX polish

**Files:**
- Modify: `hotjob/Components/Pages/Admin/AdminAccounts.razor`, `AdminCompanies.razor`, `AdminEmployers.razor`, `AdminJobs.razor`, `AdminReviews.razor`, `AdminAuditLogs.razor`, `AdminModel.razor`
- Modify: `hotjob/wwwroot/css/AdminConsole.css`
- Test: `hotjob/Tests/hotjob.Tests/AuthTests/AdminConsoleCssTests.cs`

**Interfaces:**
- Consumes: CSS classes from Task 1.
- Produces: keyboard-scrollable table regions, empty-state rows, `aria-current` pagination on the seven table pages. `AdminDashboard.razor` needs no table changes (it uses cards and links already).

- [ ] **Step 1: Write failing tests**

Add to `AdminConsoleCssTests.cs`:

- `EveryAdminTable_HasKeyboardScrollRegion` — for each of the seven page files above, read source; assert it contains `class="admin-table-region"` and `role="region"` and `tabindex="0"` and `aria-label=`; assert it does not contain `style="overflow-x:auto"`.
- `EveryAdminTable_HasEmptyStateRow` — for each of the seven files, assert it contains `admin-empty-row`.
- `AdminPaging_MarksCurrentPage` — for each of the six files with `class="page-info"` (`AdminAccounts`, `AdminCompanies`, `AdminEmployers`, `AdminJobs`, `AdminReviews`, `AdminAuditLogs`), assert `aria-current="page"` appears in the file and `disabled="@(` appears in the file.

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test HotJob/hotjob/Tests/hotjob.Tests -nologo -v q --filter "FullyQualifiedName~AdminConsoleCssTests"`
Expected: FAIL (missing markup).

- [ ] **Step 3: Apply markup polish**

In each of the seven table pages, replace the existing `<div style="overflow-x:auto">` wrapper (or add one where absent) with `<div class="admin-table-region" role="region" aria-label="<specific table name>" tabindex="0">`. Keep the `<table class="admin-table">` and all row markup unchanged. Before `</tbody>`, add an `else` branch inside the `@foreach` block that emits `<tr class="admin-empty-row"><td colspan="<column count>">No matching records.</td></tr>` when `paged.Items.Count == 0` (use the existing `@if`/`@foreach` shape without adding service calls). On the six paging pages, add `aria-current="page"` to the `.page-info` span. Keep existing `role="alert"` and `aria-busy="true"` attributes untouched. Add `.admin-table-region` and `.admin-empty-row` rules to `AdminConsole.css` using `--hj-*` tokens and a `:focus-visible` ring.

- [ ] **Step 4: Run tests and full suite**

Run: `dotnet test HotJob/hotjob/Tests/hotjob.Tests -nologo -v q --filter "FullyQualifiedName~AdminConsoleCssTests"`
Expected: PASS.
Then run: `dotnet test HotJob/hotjob/Tests/hotjob.Tests -nologo -v q`
Expected: PASS, no regressions.

- [ ] **Step 5: Verify build and commit**

Run: `dotnet build HotJob/hotjob/hotjob.csproj -nologo -v q`
Expected: build succeeds with no errors.
Then commit:

```bash
git add hotjob/Components/Pages/Admin hotjob/wwwroot/css/AdminConsole.css hotjob/Tests/hotjob.Tests/AuthTests/AdminConsoleCssTests.cs
git commit -m "feat: polish admin tables and paging accessibility"
```

---

## Final verification

- `dotnet build HotJob/hotjob/hotjob.csproj -nologo -v q` — succeeds.
- `dotnet test HotJob/hotjob/Tests/hotjob.Tests -nologo -v q` — all tests pass.
- Manual smoke: sign in as the seeded Admin; confirm `/admin` and every `/admin/*` page show only the management sidebar, the active section is highlighted, the identity and sign-out work, and the console is usable at 375/768/1024/1440px.
