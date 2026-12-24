# preview-gate-added-reference-metadata — Carry package and assembly references through an added project reference

**row:** `preview-gate-added-reference-metadata` · **pri:** `Medium` · **size:** `M` · **verified:** `e8bff1bdf19378bf50c01d1a477e58eff780536d`

## Anchors

- `src/RoslynMcp.Roslyn/Helpers/InterfacePreviewCompilationGate.cs` — verification solution for added references.
- `src/RoslynMcp.Roslyn/Helpers/MovedTypeProjectionGate.cs`

## Acceptance

- [ ] A signature needing a package type owned by a newly referenced project is not refused.

## Evidence

- Possible false refusal. P2, L2, pre-existing, I5. Source reading only.
