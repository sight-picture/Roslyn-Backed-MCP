# target-framework-tools-edit-first-element — Respect Condition in add and remove target framework

**row:** `target-framework-tools-edit-first-element` · **pri:** `Medium` · **size:** `S` · **verified:** `5a8f8bda0928a4113ad2ffcf011a1067f00583b8`

## Anchors

- `src/RoslynMcp.Roslyn/Services/ProjectMutationService.cs:271` — add, `TargetFrameworks` (`:285` singular).
- `src/RoslynMcp.Roslyn/Services/ProjectMutationService.cs:384` — remove (`:406` singular).

## Acceptance

- [ ] A project with conditional `TargetFramework(s)` elements is edited in the effective element or refused before a token; a test that fails on current code covers it.

## Evidence

- Trigger -> harm: conditional `TargetFrameworks` listed first -> the edit changes one configuration only while the preview reads as project-wide.
- P2, reach L2, origin pre-existing, I5. Code reading on origin/main 5a8f8bda; not run.
