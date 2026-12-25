# remove-central-unsupported-owner-reported-not-found — Say why remove_central cannot edit a declared package version

**row:** `remove-central-unsupported-owner-reported-not-found` · **pri:** `Low` · **size:** `S` · **verified:** `58d2b3fb59b85950f6c45a90c7a3eedbc4391436`

## Anchors

- `src/RoslynMcp.Roslyn/Services/ProjectMutationService.cs:573` — `PreviewRemoveCentralPackageVersionAsync`.

## Acceptance

- [ ] An id declared only by a wildcard, property or list Include, or declared twice outside the nearest props, is answered with the real reason. Needs an operator ruling or a major.

## Evidence

- Trigger -> harm: the id is declared, the preview says "central package version 'X' was not found"; the caller concludes it is not declared.
- P2, reach L2, origin pre-existing, I5. Better text changes published messaging on a stable tool; no ruling covers it. PR 2462 added guidance only when the nearest props declares the id (`ProjectMutationService.cs:564`); other declared ids still answer "not found".
