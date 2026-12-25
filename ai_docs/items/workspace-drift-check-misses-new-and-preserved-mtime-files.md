# workspace-drift-check-misses-new-and-preserved-mtime-files — Detect new files and timestamp-preserving edits in workspace_drift_check

**row:** `workspace-drift-check-misses-new-and-preserved-mtime-files` · **pri:** `Medium` · **size:** `M`

## Anchors

- `src/RoslynMcp.Roslyn/Services/WorkspaceDriftService.cs:57` — iterates only documents already in the solution.
- `src/RoslynMcp.Roslyn/Services/WorkspaceDriftService.cs:79` — drift requires `mtime > LoadedAtUtc`.
- `src/RoslynMcp.Roslyn/Services/WatchedTreeSnapshot.cs` — content and membership comparison added by PR #2421.

## Acceptance

- [ ] A source file added after load reports `stale: true`.
- [ ] A content change that keeps an older write time reports `stale: true`.
- [ ] An unchanged tree still reports `noop`.

## Evidence

- Impact: the tool answers `noop` while the workspace is stale, P2. Reach L2. Origin pre-existing. Route: I5.
- Read from source at `b4e67070`; no test run. Sketched in PR #2421.

## Notes

Parked 2026-12-25. Complete design is 4 PRs (test double, reload, drift, unwatched load inputs), over the file budget. Choice: A approve all four; B ship three and file the fourth (recommended); C defer. Residual: exact revert on FAT/exFAT within one load.
