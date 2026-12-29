# ADR 0057 — Undo refuses when a file no longer matches what the apply left

- **Status:** Accepted (2026-12-29)
- **Deciders:** repository maintainers; the decision to refuse is the operator's (2026-11-20)
- **Scope:** `revert_last_apply`, `revert_apply_by_sequence`, and the automatic revert of `apply_with_verify` and `apply_text_edit` verification. The same operator decision covers `apply_project_mutation` over a changed project file; that change amends this ADR
- **Supersedes:** nothing
- **Superseded by:** nothing

## Context

An undo snapshot held only pre-apply content, so a revert overwrote or deleted whatever was on disk,
including an edit made after the apply by the user or another tool, and reported `reverted: true`.

## Decision

1. An undo snapshot records, per file, the on-disk state the apply left (the post-state).
2. Before the first write or delete, every file a revert would restore must hold either its pre-apply
   content or its post-state. Otherwise the revert restores nothing and keeps the snapshot.
3. A file that cannot be read, or has no recorded post-state, passes only when it holds its pre-apply
   content.
4. The post-state is sampled when undo is published and when the change is first recorded, never after a
   failed or refused restore, so a retry cannot adopt the later edit.
5. The refusal is a result, not a thrown error: `reverted: false` with the file name (no directory) in
   the existing `message`; by sequence, the existing `reason: "revert-failed"`.
6. There is no force option. The caller puts the applied content back and retries, or reverts by hand
   or with version control.

Known limit: an edit made between the apply's write and the post-state sample, or between the check and
the restore, is not detected. The failed-persistence compensation has the same best-effort limit.

## Compatibility

| Area | Effect |
|---|---|
| Response shapes, error categories, reason codes | Unchanged; none added |
| Stable text | New `message` text for the refusal; both tool descriptions state it |
| Previously successful calls | A revert over a later edit, a deletion or a replaced file now answers `reverted: false` |
| Release class | `Fixed` in 5.x ([ADR 0043](0043-refusal-in-dto-is-a-correction.md) Rule 1: a refusal carried in existing response fields) |
| Protocol eras | Both observed on the raw wire before and after |

## Migration

- Treat `reverted: false` as "nothing was restored" and read `message`.
- To complete the revert, restore the named file to the content the apply left and call again. To keep
  the later edit, do not retry; undo the remaining changes by hand or with version control.
