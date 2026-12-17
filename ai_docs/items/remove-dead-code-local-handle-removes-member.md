# remove-dead-code-local-handle-removes-member — remove_dead_code_preview on a local or parameter handle removes the enclosing member

**row:** `remove-dead-code-local-handle-removes-member` · **pri:** `Medium` · **size:** `S` · **verified:** `02b257bab53d6b13312068d6bc8af7c537d4f70a`

## Anchors

- `src/RoslynMcp.Roslyn/Services/DeadCodeService.cs:108`
- `tests/RoslynMcp.Tests/DeadCodeIntegrationTests.cs`

## Acceptance

- [ ] A handle for an unreferenced local or parameter never previews removal of the containing member: remove only that declaration or refuse; red-first test.

## Evidence

- Trigger -> harm: handle of an unreferenced local -> `RemoveDeclaration` falls through to `FirstAncestorOrSelf<MemberDeclarationSyntax>` -> the preview deletes the whole method.
- Call path by source read, not reproduced. P1, reach L2, origin pre-existing, I5.

## Notes

2026-12-16: Cold plan review dropped row from 5.x bulk cluster as major-only: remove_dead_code_preview is stable (DeadCodeTools.cs:26), and returning null from RemoveDeclaration hits InvalidOperationException (DeadCodeService.cs:78) on a path that currently succeeds, failing docs/release-policy.md Rule 1 and ADR 0043.
