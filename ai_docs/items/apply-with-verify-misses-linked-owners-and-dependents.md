# apply-with-verify-misses-linked-owners-and-dependents — apply_with_verify reports success while an unchecked project no longer compiles

**row:** `apply-with-verify-misses-linked-owners-and-dependents` · **pri:** `Medium` · **size:** `S` · **verified:** `db33120ea228aed2a3c4de934e9dda1b90de3cc1`

## Anchors

- `src/RoslynMcp.Roslyn/Services/ApplyUndoWorkflowService.cs:187`
- `tests/RoslynMcp.Tests/ApplyWithVerifyCancellationAndScopeTests.cs`

## Acceptance

- [ ] An apply that breaks a linked owner or a dependent of the changed project is reported (or rolled back), not `applied`; red-first test.
- [ ] Linked sibling documents are current when verification compiles them.

## Evidence

- Trigger -> harm: preview changes one project; `ResolveProjectFilter` compiles only that project before and after, so errors elsewhere are not seen and nothing is reverted.
- Reproduced on 5.4.1 for a linked owner (parameter_object_preview + apply_with_verify: `applied`, `postErrorCount: 0`; `dotnet build` of the other project failed CS0246). The dependent-project case is by source read. Single-project scoping is pinned by the anchored test.
- P1, reach L2, origin pre-existing, I5. Related: `edit-linked-sibling-documents-stale-text`.
