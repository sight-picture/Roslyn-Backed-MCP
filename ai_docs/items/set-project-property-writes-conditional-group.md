# set-project-property-writes-conditional-group — Keep set_project_property out of conditional PropertyGroups

**row:** `set-project-property-writes-conditional-group` · **pri:** `Medium` · **size:** `S` · **verified:** `5a8f8bda0928a4113ad2ffcf011a1067f00583b8`

## Anchors

- `src/RoslynMcp.Roslyn/Services/ProjectMutationService.cs:206` — `PreviewSetProjectPropertyAsync` takes the first `PropertyGroup`.

## Acceptance

- [ ] With a conditional first PropertyGroup, or a conditioned property, the preview writes where the value takes effect unconditionally and leaves conditional entries unchanged; a test that fails on current code covers it.

## Evidence

- Trigger -> harm: first PropertyGroup has `Condition="'$(Configuration)'=='Debug'"` -> the value is set for Debug only, or a conditioned value is overwritten; the preview reads as an unconditional set.
- P2, reach L1, origin pre-existing, I5. Code reading on origin/main 5a8f8bda; not run. Stable tool: any new refusal or message follows release-policy.
