# Admin console shell — design

Date: 2026-11-28
Status: awaiting approval

## Intent and why

Admin accounts are Pure management: they never apply to jobs, manage applications, or use candidate/employer features. Today there is one `NavMenu.razor`, shared by `MainLayout` and `RegisterLayout`, that renders public job-board links (Home, Companies, Explore jobs, Become an employer) plus role-specific blocks. The Admin block is appended to that same menu, so an admin sees a candidate-facing navigation bar with management links tucked inside — and is still offered "Become an employer". The eight `/admin/*` pages use the generic `workspace` shell and `MainLayout`, so nothing visually marks them as a separate management area.

The goal is a dedicated, management-only navigation and layout for admins, with a focused UI/UX pass over the admin pages. Admins keep exactly the same backend authorization; only the shell changes.

## Goals

- Admins get a nav containing only management destinations: Dashboard, Accounts, Companies, Employers, Jobs, Reviews, Audit log, ML model.
- Public and candidate/employer links never render for an Admin account.
- Admin pages render inside a distinct console shell with a clearly marked active section.
- The admin pages get consistent, accessible UI polish: labelled controls, keyboard-scrollable tables, meaningful empty and loading states, correct `aria-current` on pagination, visible focus, SVG-only icons, and no horizontal scroll at 375/768/1024/1440px.
- Existing `NavMenu` auth/sign-out behavior and its tests stay green.

## Non-goals

- No changes to roles, claims, Identity seeding, or `AuthorizeView Roles="Admin"` guards.
- No changes to admin service behavior (approve/reject, toggle active, delete, train, moderate).
- Admin billing UI is in scope: plans and payments are managed at `/admin/plans` and `/admin/payments`.
- No new color palette, font, or icon library; reuse existing `--hj-*` tokens and inline SVGs.
- No destructive-action confirmation dialogs or other new behavior flows.
- No changes to the public job-seeker nav except removing its Admin block.

## Constraints and decisions already made

- **Chosen approach: dedicated `AdminLayout` + `AdminNav`, opted into per page with `@layout`.** Alternatives considered: branching the shared `NavMenu` on the Admin role (fewer files, but admin pages stay wrapped in the marketing shell and footer), and choosing the layout in `Routes.razor` from the `/admin` URL prefix (implicit, harder to test). Per-page `@layout` is explicit, testable, and matches Blazor conventions.
- **Brand consistency.** `App.razor` loads `Workspace.css`, `NavMenu.css`, then `Theme.css` last, so `Theme.css` overrides the older `NavMenu.css` rules. The UI/UX design-system search suggested a dark "glassmorphism" palette; that clashes with the established green/cream HotJob brand and is rejected. Only the transferable guidance is used: active-state marking, sticky-nav spacing, visible focus, `prefers-reduced-motion`, SVG icons, and responsive breakpoints.
- **Sign-out duplication is a deliberate call.** `AuthNavigationUiTests` invokes `NavMenu.SignOutAsync` directly and asserts on `NavMenu.razor` source text. To keep those tests stable, `NavMenu` is left untouched apart from deleting its Admin `AuthorizeView` block. `AdminNav` gets its own sign-out implementation (same JS contract `hotjobAuth.logout`, same Ok/401 vs failure handling, same full-width error row with retry) and its own tests. A later refactor can extract a shared sign-out component; that is out of scope here.
- **Auth session bootstrap is duplicated into `AdminNav` as well.** `HotJobAuthStateProvider` starts every circuit anonymous; `AuthSession.Tokens` is populated only by `hotjobAuth.me`. Today `NavMenu.OnAfterRenderAsync` does that bootstrap, so admin pages get it for free through `MainLayout`. With `AdminLayout`, that path disappears: `RedirectToLogin` would still recover the session eventually, but a fresh direct load of `/admin` would first paint its checking/access-denied branch and an empty admin nav. `AdminNav` therefore mirrors `NavMenu`'s first-render bootstrap: skip login/register paths, call `hotjobAuth.me`, `SignIn(result.ToTokens())` on success, and ignore `JSException`/`InvalidOperationException` during prerender. This preserves the current first-paint behavior and is a call, not a new requirement; a future shared bootstrap component could remove the duplication.
- Sequential awaits only; no `Task.WhenAll` over calls sharing the scoped `DbContext`.
- The build is the typecheck gate; tests are SQLite-only.

## Proposed structure

### New files

- `hotjob/Components/Layout/AdminLayout.razor` — `@inherits LayoutComponentBase`; skip link to `#main-content`, `<AdminNav />`, `<main id="main-content">` with an admin content wrapper for `@Body`. No job-seeker `Footer` (a compact admin footer with copyright and a "Back to site" link lives in the nav instead). Includes the same `blazor-error-ui` block as `MainLayout`.
- `hotjob/Components/Layout/AdminNav.razor` — management-only nav. Brand mark plus an "Admin console" eyebrow. Eight `NavLink`s to `admin`, `admin/accounts`, `admin/companies`, `admin/employers`, `admin/jobs`, `admin/reviews`, `admin/audit-logs`, `admin/model` (Dashboard uses `NavLinkMatch.All`). First-render `hotjobAuth.me` session bootstrap (see decisions). Admin identity avatar/email, sign-out button with pending/disabled/`aria-busy` state and a full-width `role="alert"` retry row, and a "Back to site" link to `/`. Collapsible on small screens with a 44×44px toggle and correct `aria-expanded`/`aria-controls`.
- `hotjob/wwwroot/css/AdminConsole.css` — all new selectors prefixed `admin-` (or scoped under `.admin-shell`) to avoid colliding with `NavMenu.css`/`Theme.css`. Uses `--hj-*` tokens. Loaded from `App.razor` **before** `Theme.css` so theme tokens still win.

### Modified files

- `hotjob/Components/App.razor` — add the `AdminConsole.css` link before `Theme.css`.
- `hotjob/Components/Layout/NavMenu.razor` — delete the `<AuthorizeView Roles="Admin">…</AuthorizeView>` block (lines 65–77). Everything else, including sign-out markup and methods, stays byte-identical.
- All eight `hotjob/Components/Pages/Admin/*.razor` — add `@layout Layout.AdminLayout` near the top. `_Imports.razor` already imports `hotjob.Components.Layout`, so no new using is needed. Keep each page's existing `@page`, `@rendermode InteractiveServer`, `AuthorizeView Roles="Admin"`, and service calls.

### UI/UX pass on admin pages (targeted, not a rewrite)

- Keep each page's `workspace`/`admin-page` structure and `workspace-header` copy; the shell provides the new chrome.
- Tables: wrap in `<div class="admin-table-region" role="region" aria-label="…" tabindex="0">` so keyboard users can scroll horizontally; add a visible caption or heading association; show an explicit empty-state row when a page has no items; keep existing loaders with `aria-busy` and errors with `role="alert"`.
- Pagination: add `aria-current="page"` to the current page indicator; keep disabled prev/next states.
- Buttons and badges: reuse `workspace-btn` / `workspace-badge` classes with existing `--hj-*` colors; ensure destructive variants keep 4.5:1 contrast and a visible focus ring.
- Forms/filters (where they exist): visible labels, helper text near the field, errors next to the field, not only at the top.
- Accessibility: no emoji icons (inline SVG only, `aria-hidden="true"` on decorative icons); 44×44px minimum touch targets; `prefers-reduced-motion` resets for any new transitions; no fixed-width containers that force horizontal scroll.
- Avoid provider-specific EF changes; no C# service logic changes are planned.

### Tests

- New `hotjob/Tests/hotjob.Tests/AuthTests/AdminNavigationUiTests.cs` using the existing `AuthUiTestContext` harness:
  - Admin role renders all eight management links and none of Home / Companies / Explore jobs / Become an employer / Applications / My jobs.
  - Non-admin role does not render management links (they remain in the shared job-seeker nav only if the role is Admin; after removal, no role gets them from `NavMenu`).
  - `NavMenu` with Admin role renders no "Admin" group label.
  - `AdminNav` sign-out success/failure mirrors `NavMenu` behavior (clears session + force reload; failure keeps session and shows "Try again").
  - `AdminNav` bootstraps the session with `hotjobAuth.me` on first render for non-login/register paths, and does not call it on login/register.
  - `AdminNav` menu toggle reports `aria-expanded` correctly.
  - Source-text assertions for the new CSS tokens and active-state rule.
- Existing `AuthNavigationUiTests` should pass unchanged; run the full suite.

## What is left to the builder

- Exact class names and CSS rule layout, as long as selectors are namespaced and use `--hj-*` tokens.
- Which small markup edits per admin page realize the table/empty-state/pagination polish, provided the page's public API, auth guard, and service calls do not change.
- Whether the compact admin footer lives in `AdminLayout` or `AdminNav` (design suggestion: `AdminLayout`, with "Back to site" in `AdminNav`).
- Test method names and fixture setup details, following `Tests/AGENTS.md`.

## Verification

- `dotnet build HotJob/hotjob/hotjob.csproj -nologo -v q`
- `dotnet test HotJob/hotjob/Tests/hotjob.Tests -nologo -v q`
- Manual smoke: sign in as seeded Admin, confirm `/admin` shows only the management console, no candidate/employer links, active section highlighted, sign-out works, and the console is usable at 375/768/1024/1440px.
