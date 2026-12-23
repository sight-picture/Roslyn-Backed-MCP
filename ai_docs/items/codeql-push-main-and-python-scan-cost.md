# codeql-push-main-and-python-scan-cost — BLOCKED: operator decision on CodeQL triggers

**row:** `codeql-push-main-and-python-scan-cost` · **pri:** `Medium` · **size:** `M` · **verified:** `b13d25947d983b6b22e5108fc834b8e5cce75e8b`

## Anchors

- `CI_POLICY.md` — § Repository Settings records default setup and forbids a duplicate advanced workflow.
- `.github/workflows/ci.yml` — no CodeQL job; scanning is GitHub default setup (dynamic workflow `CodeQL`).

## Acceptance

- [ ] Operator decides between: (a) keep default setup unchanged; (b) keep default setup and remove `python` from its languages; (c) replace default setup with an advanced workflow that scans on every code pull request and weekly on `main`, with no push-to-`main` scan.
- [ ] Before (c): GitHub's current documentation is read and it is established whether disabling default setup detaches the org security configuration `GitHub recommended` (id 17, unenforced). If it detaches, secret scanning, push protection, non-provider patterns, validity checks, Dependabot alerts and private vulnerability reporting are re-applied explicitly and verified through `gh api repos/sight-picture/Roslyn-Backed-MCP --jq .security_and_analysis`.
- [ ] For (c), order of operations with no scanning gap: merge the advanced workflow with its upload still rejected is not possible (default and advanced setup cannot both upload), so: open the workflow PR, disable default setup, re-run the PR's CodeQL job and confirm its analysis uploaded (`gh api repos/sight-picture/Roslyn-Backed-MCP/code-scanning/analyses`), then merge; if the upload fails, re-enable default setup at once.
- [ ] `CI_POLICY.md` § Repository Settings states the chosen setup and the date it was verified.

## Evidence

- State read 2026-12-22: `gh api repos/sight-picture/Roslyn-Backed-MCP/code-scanning/default-setup` returns `state: configured`, languages `actions`, `csharp`, `python`, query suite `extended`, schedule `weekly`, `updated_at 2026-12-16T00:14:36Z`.
- Attached configuration read 2026-12-22 (`gh api repos/sight-picture/Roslyn-Backed-MCP/code-security-configuration`): `GitHub recommended`, id 17, status `attached`, enforcement `unenforced`. It holds: advanced security enabled, dependency graph enabled, Dependabot alerts enabled, code scanning default setup enabled, secret scanning enabled, push protection enabled, non-provider patterns enabled, validity checks enabled, private vulnerability reporting enabled.
- Recorded decision: PR #300 (commit 294ed9d1, 2026-04-20) deleted `.github/workflows/codeql.yml` and chose default setup on purpose. That workflow scanned on pull requests and a weekly schedule with no push-to-`main` trigger; it was removed because it duplicated default setup and its SARIF upload was rejected.
- Cost: recent `CodeQL` runs take 3 to 5 minutes; per run `Analyze (csharp)` 197 to 276 s, `Analyze (python)` 32 to 53 s, `Analyze (actions)` 31 to 44 s (runs 51197745240, 51196651802, 51115897065). Every merge to `main` triggers one run; the CI audit of 2026-12-22 counted 183 push-to-`main` runs among 461.
- Python scope: one tracked file, `eng/intake-from-issues.py` (8,421 bytes by the languages API).
- Impact: compute cost only; no defect. Reach: every merge. Origin: pre-existing.

## Context

- Option (b) stops scanning the one Python script; option (c) leaves `main` alert state up to a week stale and pull-request alert comparison without a fresh base analysis. Both make some findings arrive later, so neither is taken without the operator.
- The agent that filed this row changed no setting.
