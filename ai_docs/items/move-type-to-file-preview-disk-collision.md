# move-type-to-file-preview-disk-collision — Refuse on-disk destination collisions in move_type_to_file_preview

**row:** `move-type-to-file-preview-disk-collision` · **pri:** `High` · **size:** `S` · **verified:** `76384871b90d6272449a9a0a8cc3570a23b79825`

## Anchors

- `src/RoslynMcp.Roslyn/Services/TypeMoveService.cs:91`

## Acceptance

- [ ] `move_type_to_file_preview` refuses via `DestinationFileCollision.ThrowIfOccupied` when `resolvedTargetPath` already exists on disk outside the loaded workspace, before storing a preview token.
- [ ] Red-first test covering an untracked on-disk collision; ADR and migration note recorded for stable wire change.

## Evidence

- Impact P0, reach L3, origin pre-existing (`I5`, split from `generated-type-name-validation-and-collision`).
- `move_type_to_file_preview` is `stable` (`ServerSurfaceCatalog.Refactoring.cs:26`); `ResolveTargetPath` checks workspace documents only and omits `File.Exists`. Refusing an untracked file turns a success into a thrown `PublicInvalidOperationException` (major-only under `docs/release-policy.md` Rule 1).
