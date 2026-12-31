# split-class-duplicates-moved-member-doc-comment — Move a member doc comment with the member in split_class instead of copying it

**row:** `split-class-duplicates-moved-member-doc-comment` · **pri:** `Medium` · **size:** `S` · **verified:** `08a470bf52f15b2e39958ecaf19865a32ff7446d`

## Anchors

- `src/RoslynMcp.Roslyn/Services/ClassSplitOrchestrator.cs`

## Acceptance

- [ ] A split member with a `///` comment has it only in the new file; red-first test.

## Evidence

- By reading (bulk implementer 2026-12-31), `KeepExteriorTrivia`; not reproduced. P2, reach L0, origin pre-existing, I5.
