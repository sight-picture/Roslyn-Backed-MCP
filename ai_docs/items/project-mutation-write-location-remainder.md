# project-mutation-write-location-remainder — Keep project mutations out of shadowed or conditional elements

**row:** `project-mutation-write-location-remainder` · **pri:** `Medium` · **size:** `S` · **verified:** `24f07ddac36f7766c6d34a349a850ad8d4c1e0b8` · **deps:** `set-project-property-writes-conditional-group`

## Anchors

- `src/RoslynMcp.Roslyn/Services/ProjectMutationService.cs:315`
- `src/RoslynMcp.Roslyn/Services/ProjectMutationService.cs:478`

## Acceptance

- [ ] Add/remove target framework previews edit the declaration that takes effect, not the first element regardless of Condition.
- [ ] set_conditional_property_preview does not report success for a write that a later unconditional declaration overrides.
- [ ] A test that fails on current code covers each.

## Evidence

- Trigger -> harm: a conditioned first TargetFramework element, or a later unconditional declaration after the condition group -> the preview succeeds and the evaluated value does not change.
- P2, reach L2, origin pre-existing, I5. Code reading on 24f07dda; not run. Found by cold plan review of the version-bump cluster.
