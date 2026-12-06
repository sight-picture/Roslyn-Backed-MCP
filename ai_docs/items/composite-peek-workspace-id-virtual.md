# composite-peek-workspace-id-virtual — Make BoundedStore.PeekWorkspaceId virtual

**row:** `composite-peek-workspace-id-virtual` · **pri:** `Low` · **size:** `M`

## Anchors

- `src/RoslynMcp.Core/Services/BoundedStore.cs`
- `src/RoslynMcp.Roslyn/Services/CompositePreviewStore.cs`

## Acceptance

- [ ] `BoundedStore.PeekWorkspaceId` and `Invalidate` are `virtual` and `CompositePreviewStore` overrides them instead of hiding with `public new`, so a `BoundedStore` reference resolves through disk.

## Evidence

- Row text from PR 2006 follow-up filing. Detail file added 2026-12-05 because the lint requires one for a code-touching row; the premise was not re-derived.
