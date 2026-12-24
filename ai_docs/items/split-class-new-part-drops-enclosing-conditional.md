# split-class-new-part-drops-enclosing-conditional — Keep the enclosing #if on the part split_class creates

**row:** `split-class-new-part-drops-enclosing-conditional` · **pri:** `Medium` · **size:** `S` · **verified:** `f45968955835e274198140aeebccec47e9ec31c1`

## Anchors

- `src/RoslynMcp.Roslyn/Services/ClassSplitOrchestrator.cs:152` — `CreatePartialPart` replaces the leading trivia.
- `src/RoslynMcp.Roslyn/Services/ClassSplitOrchestrator.cs:174` — `CreateCompilationUnit` carries directive chains of imports and symbol definitions only.

## Acceptance

- [ ] Splitting a type wrapped in `#if X` compiles with and without X after apply, or the preview refuses; red-first test.

## Evidence

- Trigger: `#if X` wraps the split type. Harm: without X the new file still declares the type with the moved members. P2, L2, origin pre-existing, I-row I5. By reading, not reproduced.
