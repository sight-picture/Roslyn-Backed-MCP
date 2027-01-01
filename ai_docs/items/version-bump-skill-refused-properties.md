# version-bump-skill-refused-properties — Fix the shipped version-bump skill

**row:** `version-bump-skill-refused-properties` · **pri:** `High` · **size:** `S` · **verified:** `777d1e1ac961e34c575fab55694386126ee4aec0`

## Anchors

- `skills/version-bump/SKILL.md:74-101`
- `src/RoslynMcp.Roslyn/Services/ProjectMutationService.cs:17-28`
- `src/RoslynMcp.Host.Stdio/Tools/ProjectMutationTools.cs:119`

## Acceptance

- [ ] Following the skill bumps the version of a sample project, by a supported tool route.
- [ ] One preview per distinct project file: a second token for one file is now refused after the first apply.
- [ ] `just verify-skills` passes.

## Evidence

- Finding: P1, reach L0, origin pre-existing, I5. Trigger -> harm: any use of the skill gets a refusal instead of a preview.
- Call path confirmed by a cold plan reviewer from source; not run.
