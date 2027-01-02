# record-field-satellites-include-nested-namesake — Collect record satellite members from the target type only

**row:** `record-field-satellites-include-nested-namesake` · **pri:** `Medium` · **size:** `S` · **verified:** `b429219eded2f022b7ee22676d69799a37372e7a`

## Anchors

- `src/RoslynMcp.Roslyn/Services/SymbolRefactorService.cs:1769`

## Acceptance

- [ ] The record-field satellite preview ignores declarations of a same-named other type; a test that fails on current code covers it.

## Evidence

- Trigger -> harm: a nested type with the target record's name in the same file -> its members are treated as the target's satellites.
- P2, reach L2, origin pre-existing, I5. Code reading on origin/main; not run.
