# sibling-preview-tokens-dropped-after-auto-reload — Check whether a second preview token survives applying the first in the hosted server

**row:** `sibling-preview-tokens-dropped-after-auto-reload` · **pri:** `Medium` · **size:** `M` · **verified:** `ede86ab2942c7ad622d02fdb8522c6436f90c733`

## Anchors

- `src/RoslynMcp.Roslyn/Services/PreviewStore.cs:29`
- `src/RoslynMcp.Roslyn/Services/WorkspaceExecutionGate.cs:319`
- `src/RoslynMcp.Roslyn/Services/WorkspaceManager.cs:1361`

## Acceptance

- [ ] A gate-level test previews A and B, applies A, then redeems B; fix or close as not reproducible.

## Evidence

- Source trace only, NOT reproduced: apply bumps the version and marks stale; the next write auto-reloads and bumps again; PreviewStore span 1 then drops B. Existing tests call services directly and skip the gate. P2, reach L1, origin pre-existing, I5.
