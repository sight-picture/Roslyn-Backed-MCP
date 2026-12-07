# persistent-composite-orphan-and-cleanup-race — Sweep orphan composite payloads; race-safe cleanup

**row:** `persistent-composite-orphan-and-cleanup-race` · **pri:** `Low` · **size:** `S`

## Anchors

- `src/RoslynMcp.Roslyn/Services/PersistentCompositeStorage.cs`

## Acceptance

- [ ] Corrupt composite payloads are TTL-swept, and `CleanupExpiredClaimArtifacts` enumerates version directories with `TryEnumerateVersionDirectories` race handling and cannot throw from the constructor.

## Evidence

- Row text from PR 2006 follow-up filing. Detail file added 2026-12-05 because the lint requires one for a code-touching row; the premise was not re-derived.
