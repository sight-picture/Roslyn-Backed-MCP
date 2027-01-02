# solution-wide-type-short-name-first-match — Refuse an ambiguous short type name in solution-wide lookups

**row:** `solution-wide-type-short-name-first-match` · **pri:** `Medium` · **size:** `M` · **verified:** `24f07ddac36f7766c6d34a349a850ad8d4c1e0b8`

## Anchors

- `src/RoslynMcp.Roslyn/Services/BulkRefactoringService.cs:251`
- `src/RoslynMcp.Roslyn/Services/TypeConsumersService.cs:148`

## Acceptance

- [ ] Both routes refuse or report a short name that matches several types instead of choosing by enumeration order.
- [ ] bulk_replace_type_preview is stable: its refusal stays inside the 5.x contract per docs/release-policy.md.

## Evidence

- Trigger -> harm: two types share a short name -> the replacement targets whichever is enumerated first.
- P2, reach L2, origin pre-existing, I5. Code reading on 24f07dda; not run.

## Notes

Same mechanism, code reading 2027-01-02: TypeScaffolder.cs:155-160 resolves a short base or interface name to whichever type enumerates first.
