# unresolved-analyzer-strip-reload-loop — Strip unresolved analyzer references without writing project files

**row:** `unresolved-analyzer-strip-reload-loop` · **pri:** `Medium` · **size:** `S` · **verified:** `ed35ec1bda3ec973c9084452a2024808cffb0a22`

## Anchors

- `src/RoslynMcp.Roslyn/Services/UnresolvedAnalyzerReferenceStripper.cs:93`
- `tests/RoslynMcp.Tests/UnresolvedAnalyzerReferenceStripperTests.cs`

## Acceptance

- [ ] Stripping leaves project file bytes and last-write time unchanged and removes the reference; a fresh load and a reload report isStale false.

## Evidence

- I5: P2, reach L0, origin pre-existing. Planner reported a live reproduction on the installed server (csproj last-write moved, isStale true after reload).
- Prerequisite of loadasync-watch-registered-after-initial-load. The planned cluster (PR A) awaits operator D5 approval.
