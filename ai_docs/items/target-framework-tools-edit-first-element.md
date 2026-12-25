# target-framework-tools-edit-first-element — Respect Condition in add and remove target framework

**row:** `target-framework-tools-edit-first-element` · **pri:** `Medium` · **size:** `S` · **verified:** `58d2b3fb59b85950f6c45a90c7a3eedbc4391436`

## Anchors

- `src/RoslynMcp.Roslyn/Services/ProjectMutationService.cs:291` — add, `TargetFrameworks` (`:305` singular).
- `src/RoslynMcp.Roslyn/Services/ProjectMutationService.cs:404` — remove (`:426` singular).

## Acceptance

- [ ] A project with conditional `TargetFramework(s)` elements is edited in the effective element or refused before a token; a test that fails on current code covers it.

## Evidence

- Trigger -> harm: conditional `TargetFrameworks` listed first -> the edit changes one configuration only while the preview reads as project-wide.
- P2, reach L2, origin pre-existing, I5. Code reading on origin/main 58d2b3fb; not run.
