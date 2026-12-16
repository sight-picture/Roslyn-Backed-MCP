# split-class-preview-destination-collision — Refuse occupied destination paths in split_class_preview

**row:** `split-class-preview-destination-collision` · **pri:** `Medium` · **size:** `S` · **verified:** `76384871b90d6272449a9a0a8cc3570a23b79825`

## Anchors

- `src/RoslynMcp.Roslyn/Services/ClassSplitOrchestrator.cs:110`

## Acceptance

- [ ] `split_class_preview` refuses via `DestinationFileCollision.ThrowIfOccupied` when `newFilePath` already holds a workspace document or an on-disk file, before storing the composite preview token.
- [ ] Red-first test covering both workspace-document and on-disk collisions.

## Evidence

- Impact P0, reach L3, origin pre-existing (`I5`, observed during `generated-type-names` plan/impl review). `split_class_preview` is `experimental` (`ServerSurfaceCatalog.Orchestration.cs:30`) and 5.x-eligible.
