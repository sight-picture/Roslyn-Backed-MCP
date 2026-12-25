# set-project-property-writes-conditional-group — Keep set_project_property out of conditional PropertyGroups

**row:** `set-project-property-writes-conditional-group` · **pri:** `Medium` · **size:** `S` · **verified:** `58d2b3fb59b85950f6c45a90c7a3eedbc4391436`

## Anchors

- `src/RoslynMcp.Roslyn/Services/ProjectMutationService.cs:226` — `PreviewSetProjectPropertyAsync` takes the first `PropertyGroup`.

## Acceptance

- [ ] With a conditional first PropertyGroup, or a conditioned property, the preview writes where the value takes effect unconditionally and leaves conditional entries unchanged; a test that fails on current code covers it.

## Evidence

- Trigger -> harm: first PropertyGroup has `Condition="'$(Configuration)'=='Debug'"` -> the value is set for Debug only, or a conditioned value is overwritten; the preview reads as an unconditional set.
- P2, reach L1, origin pre-existing, I5. Code reading on origin/main 58d2b3fb; not run. Stable tool: any new refusal or message follows release-policy.
