# split-class-later-partial-part-member-not-found — Find members declared in a later partial part of the same file

**row:** `split-class-later-partial-part-member-not-found` · **pri:** `Medium` · **size:** `S` · **verified:** `b429219eded2f022b7ee22676d69799a37372e7a`

## Anchors

- `src/RoslynMcp.Roslyn/Services/ClassSplitOrchestrator.cs:68`

## Acceptance

- [ ] split_class_preview finds a requested member declared in any same-file part; a test that fails on current code covers it.

## Evidence

- Trigger -> harm: member declared in the second partial part of the type in one file -> "Member(s) not found".
- P2, reach L2, origin pre-existing, I5. Code reading on origin/main; not run.
