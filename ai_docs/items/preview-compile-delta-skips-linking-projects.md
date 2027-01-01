# preview-compile-delta-skips-linking-projects — Check projects that link a changed source file in the preview compile delta

**row:** `preview-compile-delta-skips-linking-projects` · **pri:** `Medium` · **size:** `S` · **verified:** `777d1e1ac961e34c575fab55694386126ee4aec0`

## Anchors

- `src/RoslynMcp.Roslyn/Helpers/PreviewCompilationDelta.cs:45-48`

## Acceptance

- [ ] Repro first: a file linked into an unrelated project, changed so that project stops compiling; the preview refuses. If it cannot be reproduced, close as wrong premise.

## Evidence

- Finding: P2, reach L2, origin pre-existing, I5. Trigger -> harm: extraction in a linked file breaks the linking project and the preview does not report it.
- Code read by a cold reviewer only; NOT VERIFIED.
