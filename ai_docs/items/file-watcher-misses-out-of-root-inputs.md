# file-watcher-misses-out-of-root-inputs — Notice edits to load inputs outside the watched root or extensions

**row:** `file-watcher-misses-out-of-root-inputs` · **pri:** `Medium` · **size:** `M` · **deps:** `reload-staleness-content-comparison,workspace-drift-check-misses-new-and-preserved-mtime-files`

## Anchors

- `src/RoslynMcp.Roslyn/Services/WorkspaceManager.cs`
- `src/RoslynMcp.Roslyn/Services/WorkspaceDriftService.cs`
- `src/RoslynMcp.Roslyn/Services/FileWatcherService.cs` (`WatchedExtensions`)

## Acceptance

- [ ] A preserved-write-time edit during reload of an out-of-root explicit import leaves the workspace stale; so does an ancestor `Directory.Build.props` created mid-load.
- [ ] Drift reports a changed load input outside the watched snapshot: project file, evaluated import, `Directory.Build.props/.targets/.rsp`, `Directory.Packages.props`, `global.json`, `NuGet.config`, linked file, metadata or analyzer reference binary.
- [ ] Drift reports a new file matching an out-of-root `Compile` glob or any `AdditionalFiles` glob (includes `.razor`).
- [ ] Two quiet reloads of an unchanged solution end fresh.
- [ ] A between-load edit of such an input sets the stale flag, or the row records the decision that drift-only detection is enough (the planned design adds no watcher and does not meet this box).
- [ ] Each behavior has a test that fails on current code.

## Evidence

- P2, L2, pre-existing. Operator decision 2026-12-25: ship the test-double, reload and drift parts; defer this one.
- Design: a session-held load-input ledger (content files hashed; binaries by length and stamps), previous paths stamped before a reload and re-evaluated first if any differ, evaluated after the load on first load. Measure evaluation cost; stat/hash only files the load already reads, checked against ADR 0053.
- Without a change time, a same-length rebuild with a preserved mtime is missed unless binaries are hashed.
