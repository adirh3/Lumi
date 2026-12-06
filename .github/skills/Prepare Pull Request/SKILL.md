---
name: Prepare Pull Request
description: Workflow for coding agents preparing, opening, or updating a pull request in Lumi — scoping, UX/design review, mandatory independent code review, and PR gates.
---

# Prepare Pull Request

Use this skill whenever the user asks to create, open, prepare, or update a pull request in
`adirh3/Lumi` (including when addressing maintainer PR feedback). General coding, persistence,
localization, platform, and UI-testing conventions already live in [AGENTS.md](../../../AGENTS.md)
and [CONTRIBUTING.md](../../../CONTRIBUTING.md); this skill covers the PR-readiness gates on top
of them.

## 1. Check scope and root cause

- **One PR = one coherent change.** Split unrelated fixes, secondary features, or follow-up safety
  nets into separate PRs, and note explicitly what was deferred.
- **Keep only what fits the confirmed root cause.** Once the real cause is reproduced and proven,
  remove speculative recovery, fallback, or workaround layers built under earlier assumptions.
- **Reuse existing Lumi boundaries.** Prefer extending existing lifecycles, caches, tools, and
  Strata controls over introducing parallel abstractions, new tools, vendored package overrides,
  or extra system-prompt prose. Do not add migrations for unreleased dev-only states.

## 2. UX & design review *(if UI, copy, shortcuts, or user flows changed)*

- **Agree on major UX first.** New surfaces/pages, navigation changes, or significant flow changes
  need an agreed issue with a sketch or mockup before implementation (see
  [CONTRIBUTING.md](../../../CONTRIBUTING.md)).
- **Check design fit and real rendering.** Keep chrome quiet and consistent with Strata; avoid
  extra buttons, modal sheets, or heavy custom styling when an existing control or anchored flyout
  fits. Verify the real UI in an isolated profile (`LUMI_APPDATA_DIR`), checking error/empty states
  across every affected view, overlays/z-order, focus/shortcuts, light/dark, and localization.

## 3. Mandatory independent code review

- **Review with fresh context before opening.** Launch an independent reviewer subagent (or a clean
  review pass without author assumptions) over the complete diff against the PR base branch
  (`upstream/main` on forks, `origin/main` on direct clones), including any uncommitted or
  untracked changes and surrounding callers.
- **Audit specifically for:**
  1. Scope creep, dead/unwired flags or handlers, and simpler alternatives using existing patterns.
  2. Real failure boundaries that mocks hide — crash/restart persistence, `Auto-Save Chats`
     toggles, live-tail vs. SQLite history, cancellation/reconnect races, and window-close vs.
     app-exit vs. OS-shutdown behavior.
  3. Adjacent feature regressions (e.g., starter fill-in, `All chats` → notification → `Back`,
     Strategies, BYOK-only steering) and whether new tests actually fail without the fix.
- **Fix verified material findings** before opening the PR; defer non-blocking ideas instead of
  expanding scope.
- **On review follow-ups:** re-verify **every** open maintainer comment on the exact new commit
  before pushing. Do not push merge-only updates or claim a finding is fixed without reproducing
  that it is gone.

## 4. PR gates and clean submission

- **Sync cleanly with the base branch** (`upstream/main` on forks, `origin/main` on direct clones).
  Inspect any merge-conflict resolution against both parents and re-run validation on the final
  commit.
- **Verify PR-specific gates:**
  - Focused tests pass (plus a `Release` build if `#if DEBUG`, platform guards, or test fixtures
    changed).
  - If you added, renamed, removed, or re-categorized any desktop or mobile test with
    `[Trait("Category", "CoreQA")]` (class- or method-level), update `tools/qa-core-coverage.json`
    and run `pwsh -NoProfile -File tools/Test-LumiQa.ps1 -Suite Core`.
  - If adding a native GPU, WebView2, Skia, or STA-dispatcher test class, register it in
    `tools/Test-LumiTestsInBatches.ps1`.
  - If `Strata/` changed, land the companion `adirh3/Strata` PR first so Lumi pins a fetchable
    commit; otherwise leave `Strata/` untouched.
- **Complete `.github/PULL_REQUEST_TEMPLATE.md` honestly.** State the problem, root cause,
  deferred scope, exact validation commands/results (including what was not run), independent
  review summary, and redacted UI screenshots/recordings for UI changes.
- **Confirm before pushing/opening** unless the user already asked you to push and create the PR.
