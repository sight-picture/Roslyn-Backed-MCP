# release-policy-requalify-parked-major-rows — Unpark or confirm the BLOCKED release-policy rows

**row:** `release-policy-requalify-parked-major-rows` · **pri:** `Medium` · **size:** `S`

## Anchors

- `ai_docs/backlog.md`
- `docs/release-policy.md`

## Acceptance

Operator decision row. `docs/release-policy.md` § Corrections And Security Removals requires before/after raw-wire evidence (every supported protocol era) from the implementing agent before any row is qualified for a minor under Rule 1 (shape and error category unchanged) or Rule 2 (leaked caller input, paths or filter text removed, ADR + migration note). That evidence needs the change itself, so per-row qualification is implementation work, not a metadata sweep. This row records the desk classification only; no row below has been re-qualified.

Desk buckets, re-derived 2026-12-05 at 2f4c6e8f (ids only; locate with `backlog.mjs get`):

| bucket | status | rows |
|---|---|---|
| A: changes error category or published message/shape (fails Rule 1 on its face) | stays parked major-only on desk classification (operator decision 2026-12-05) | extract-type-external-construction-sites, extract-type-partial-overload-identity, extract-type-protected-member-external-consumers, document-and-type-not-found-report-invalid-operation, type-extraction-bare-invalid-operation-refusals, extract-type-partial-refusal-message-and-dup-loops, interface-conflict-check-plain-ioe-first-project, type-extraction-service-refusals-public-message, refactoring-service-plain-caller-refusals, mutating-member-dto-flat-location-fields, code-action-preview-invalid-operation-classification (same publish mechanism as its siblings) |
| A, Rule 2 candidate | `linked-preview-diff-refusal-filename` (filename redaction qualifies for Rule 2; do not mark Rule 2 n/a) | linked-preview-diff-refusal-filename |
| B: plausible Rule 1 corrections or ADR 0043 refusals-in-DTO, still `BLOCKED:` so remediation selection skips them | NOT unparked (operator decision 2026-12-05) | editorconfig-section-source-path-matching, editorconfig-writer-effective-section-precedence, test-run-global-json-fail-closed-authority, workspace-close-global-build-server-shutdown |
| D: other parked citations to bucket when touched | unclassified | editorconfig-writer-eol-normalization (selectable, not `BLOCKED:`; item line 13 asks for a release-impact check), rebase-refusal-thrown-vs-dto-consistency, not-found-metadata-only-message-classification (item line 22), cross-project-type-name-first-match (item line 15), undo-reload-failure-reports-success (stale "current-major-only" block at lines 33-39), executed-log-line-leaks-filter-and-paths (line 26 "reopen at the next major") |

- [x] Stale wording in `executed-log-line-leaks-filter-and-paths` (line 14 "ship in the next major"; line 28 "must first amend docs/release-policy.md:24-29", satisfied by ADR 0041 / PR 2168) corrected. Line 14 keeps that retiring event 3001 or changing non-leak fields stays major.
- [ ] Operator decides whether bucket B is unparked (rewrite its `BLOCKED:` head to "qualify Rule 1 / ADR 0043 first") so remediation can pick each row; each unparked row then carries its own raw-wire before/after evidence.
- [ ] Bucket D rows are classified into A or B (or unparked) when next touched.

Line pins in `editorconfig-writer-eol-normalization`, `editorconfig-section-source-path-matching` and `contract-breaking-fragment-adr-migration-ungated` belong to the open row `release-policy-line-pins-cite-heading`; not touched here.

## Evidence

- `docs/release-policy.md` § Corrections And Security Removals ("Who classifies"): the implementing agent supplies raw before/after wire captures on the base commit and on the change.
- PR 2168 merged that section and `docs/decisions/0041-stable-corrections-and-security-exception.md`; the old citations predate it.
- The cross-project public-refusal row shipped in #2271. ADR 0049 records its 5.x Rule 2 qualification and supersedes the old prerequisite note in the closed row.
- Rows already closed since the original list: editorconfig-reader-fidelity, rebase-changed-document-silent-drop, native-test-filter-public-projection. `extract-type-static-initialization-order` was re-evaluated under ADR 0043 (2026-11-21) and stays `BLOCKED:` major-only (bucket A).

## Context

- A row's old "major-only" call may be right even under the new rules; bucket A is that call made from the row's own stated change, not from wire evidence.
