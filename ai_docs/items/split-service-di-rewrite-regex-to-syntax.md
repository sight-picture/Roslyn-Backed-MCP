# split-service-di-rewrite-regex-to-syntax — Replace the regex DI registration rewrite with a syntax-based one

**row:** `split-service-di-rewrite-regex-to-syntax` · **pri:** `Medium` · **size:** `M`

## Anchors

- `src/RoslynMcp.Roslyn/Services/SymbolRefactorService.cs`
- `tests/RoslynMcp.Tests/CompositeSplitServiceDiPreviewTests.cs`

## Acceptance

- [ ] Registrations on any receiver name (including `builder.Services`), non-generic forms and `typeof` forms are rewritten or warned, with red-first tests per form.
- [ ] `TryAdd` with `typeof` or a non-`services` receiver is warned.

## Evidence

- Plan sketch of split-service-compose-same-file-registration-mutation (merged).

## Notes

2026-12-16: PR #2360 removed the regex rewrite (FindRegistrationStatements is syntax-based and follows chained calls). It still matches only generic Add*/TryAdd* calls on the identifier `services`. Forms the DI scan sees are warned; TryAdd with typeof or another receiver is in neither and is silent (named once, I6).
