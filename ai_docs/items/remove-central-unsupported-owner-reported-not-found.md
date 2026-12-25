# remove-central-unsupported-owner-reported-not-found — Say why remove_central cannot edit a declared package version

**row:** `remove-central-unsupported-owner-reported-not-found` · **pri:** `Low` · **size:** `S` · **verified:** `5a8f8bda0928a4113ad2ffcf011a1067f00583b8` · **deps:** `central-package-mutation-evaluated-owner`

## Anchors

- `src/RoslynMcp.Roslyn/Services/ProjectMutationService.cs:496` — `PreviewRemoveCentralPackageVersionAsync`.

## Acceptance

- [ ] An id declared only by a wildcard, property or list Include, or declared twice outside the nearest props, is answered with the real reason. Needs an operator ruling or a major.

## Evidence

- Trigger -> harm: the id is declared, the preview says "central package version 'X' was not found"; the caller concludes it is not declared.
- P2, reach L2, origin pre-existing, I5. Better text changes published messaging on a stable tool; no ruling covers it. Depends on PR 2462 (unmerged at filing).
