# remove-dead-code-local-handle-removes-member — remove_dead_code_preview on a local or parameter handle removes the enclosing member

**row:** `remove-dead-code-local-handle-removes-member` · **pri:** `Medium` · **size:** `S` · **verified:** `db33120ea228aed2a3c4de934e9dda1b90de3cc1`

## Anchors

- `src/RoslynMcp.Roslyn/Services/DeadCodeService.cs:108`
- `tests/RoslynMcp.Tests/DeadCodeIntegrationTests.cs`

## Acceptance

- [ ] A handle for an unreferenced local or parameter never previews removal of the containing member: remove only that declaration or refuse; red-first test.

## Evidence

- Trigger -> harm: handle of an unreferenced local -> `RemoveDeclaration` falls through to `FirstAncestorOrSelf<MemberDeclarationSyntax>` -> the preview deletes the whole method.
- Call path by source read, not reproduced. P1, reach L2, origin pre-existing, I5.
