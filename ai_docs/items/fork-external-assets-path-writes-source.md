# fork-external-assets-path-writes-source — Keep a fork restore from rewriting the source assets file

**row:** `fork-external-assets-path-writes-source` · **pri:** `Medium` · **size:** `M` · **verified:** `777d1e1ac961e34c575fab55694386126ee4aec0`

## Anchors

- `src/RoslynMcp.Roslyn/Services/ForkPathAdmission.cs:37-41`
- `src/RoslynMcp.Roslyn/Services/WorkspaceForkApplyService.cs:796-801`

## Acceptance

- [ ] A fork of a project with an absolute external intermediate path leaves the source `project.assets.json` unchanged, or is refused before restore.
- [ ] Cover the later fork build writing the same intermediate folder (NOT VERIFIED).
- [ ] A refusal here reverses the "does not refuse" acceptance and test of `fork-restore-recorded-package-roots`; say so in the change.

## Evidence

- Finding: P2, reach L2, origin pre-existing, I5 (cold reviewer: not I0/I3; the file is a regenerable restore output). Trigger -> harm: fork restore writes fork paths into the source assets file.
- Source trace only; not reproduced.
