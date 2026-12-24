# identifier-validation-refusals-masked — Publish invalid-identifier refusals from rename and scaffold previews

**row:** `identifier-validation-refusals-masked` · **pri:** `Medium` · **size:** `M` · **verified:** `f45968955835e274198140aeebccec47e9ec31c1`

## Anchors

- `src/RoslynMcp.Roslyn/Services/RefactoringService.cs:77` and `:152` — rename paths.
- `src/RoslynMcp.Roslyn/Services/TypeScaffolder.cs:32`
- `src/RoslynMcp.Roslyn/Services/BatchTestScaffolder.cs:299`
- `src/RoslynMcp.Roslyn/Helpers/IdentifierValidation.cs:25` — the public variant already exists.

## Acceptance

- [ ] An invalid or keyword name on each route returns public guidance that does not echo the input.
- [ ] Release class is settled before any change: new published text on a stable tool needs the next major or an operator ruling.

## Evidence

- Trigger: a keyword or malformed name. Harm: the caller cannot tell the name was rejected. P2, L2, origin pre-existing, I-row I5. By reading, not reproduced.
- Release policy Rule 1 treats the new text on a stable tool as breaking; `refactoring-service-plain-caller-refusals` does not list these sites.
