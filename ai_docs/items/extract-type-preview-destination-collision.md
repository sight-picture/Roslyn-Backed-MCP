# extract-type-preview-destination-collision — Refuse occupied destination paths in extract_type_preview

**row:** `extract-type-preview-destination-collision` · **pri:** `High` · **size:** `S` · **verified:** `76384871b90d6272449a9a0a8cc3570a23b79825`

## Anchors

- `src/RoslynMcp.Roslyn/Services/TypeExtractionService.cs:156`

## Acceptance

- [ ] `extract_type_preview` refuses via `DestinationFileCollision.ThrowIfOccupied` when `resolvedTargetPath` already holds a workspace document or an on-disk file, before storing a preview token.
- [ ] Red-first test covering workspace-document and on-disk collisions; ADR and migration note recorded for stable wire change.

## Evidence

- Impact P0, reach L3, origin pre-existing (`I5`, split from `generated-type-name-validation-and-collision`).
- `extract_type_preview` is `stable` (`ServerSurfaceCatalog.Refactoring.cs:34`); refusing a currently-succeeding preview turns a success into a thrown `PublicInvalidOperationException` (major-only under `docs/release-policy.md` Rule 1).
