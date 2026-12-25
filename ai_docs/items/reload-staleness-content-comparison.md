# reload-staleness-content-comparison — Decide mid-reload staleness by content, not file timestamps

**row:** `reload-staleness-content-comparison` · **pri:** `Medium` · **size:** `M`

## Anchors

- `src/RoslynMcp.Roslyn/Services/FileWatcherService.cs`
- `src/RoslynMcp.Roslyn/Services/WorkspaceManager.cs`

## Acceptance

- [ ] A mid-load edit with a preserved or coarse mtime leaves the workspace stale; a duplicate event for an already-loaded write still clears; no clock dependence in the decision.

## Evidence

- PR 2050 re-review: ClearStaleIfNoExternalEditSince survives iff the newest ExternalEdit file time >= load start; mtime-preserving writers and coarse filesystems (FAT ~2s, HFS+ 1s, network shares) fall through. Deletes/renames are timed by arrival and have no test.

## Notes

2026-12-23 re-derived at b4e67070: PR #2421 does not cover this. ReloadAsync captures the baseline before the load (WorkspaceManager.cs:700) and clears with ClearStaleIfNoExternalEditSince (:738); content is compared only after a watcher buffer overflow, so a normal event for a timestamp-preserving overwrite (File.Copy) made while reload reads disk is cleared and the workspace reports fresh over stale content. Impact P2, reach L2, origin pre-existing (I5); priority raised to Medium. Sketched in PR #2419.

Parked 2026-12-25 with workspace-drift-check-misses-new-and-preserved-mtime-files; same choice and plan.
