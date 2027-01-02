# project-mutation-write-location-remainder — Keep conditional property writes out of shadowed groups

**row:** `project-mutation-write-location-remainder` · **pri:** `Medium` · **size:** `S`

## Anchors

- `src/RoslynMcp.Roslyn/Services/ProjectMutationService.cs:478`

## Acceptance

- [ ] set_conditional_property_preview does not report success for a write that a later unconditional declaration overrides; a test that fails on current code covers it.

## Evidence

- Trigger -> harm: a later unconditional declaration after the condition group -> the preview succeeds and the evaluated value does not change.
- P2, reach L2, origin pre-existing, I5. Code reading; not run. Target-framework element selection is tracked by target-framework-tools-edit-first-element.
