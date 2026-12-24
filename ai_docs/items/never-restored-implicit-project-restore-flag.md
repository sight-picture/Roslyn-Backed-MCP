# never-restored-implicit-project-restore-flag — Report restore-required for a never-restored project with only implicit packages

**row:** `never-restored-implicit-project-restore-flag` · **pri:** `Medium` · **size:** `M` · **verified:** `f45968955835e274198140aeebccec47e9ec31c1`

## Anchors

- `src/RoslynMcp.Roslyn/Services/RestoreStalenessDetector.cs:249` — no expectations plus no assets file returns false.
- `src/RoslynMcp.Roslyn/Services/WorkspaceLoadFinalizer.cs:68` — the only other signal is a load diagnostic.

## Acceptance

- [ ] A never-restored netstandard2.0 project with no explicit package reference loads with `restoreRequired: true`, or the row closes with a test showing a load diagnostic already sets it.
- [ ] A restored project of the same shape stays `false`, including after its packages were purged and restored.

## Evidence

- Trigger: load before the first restore. Harm: status does not ask for a restore and auto-restore is skipped, then compile_check reports errors. P2, L2, origin pre-existing, I-row I5. By reading, not reproduced; a load diagnostic may cover it.
