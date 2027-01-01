# fork-restore-recorded-package-roots — Restore the fork with the source's recorded package roots

**row:** `fork-restore-recorded-package-roots` · **pri:** `Medium` · **size:** `M` · **verified:** `777d1e1ac961e34c575fab55694386126ee4aec0`

## Anchors

- `src/RoslynMcp.Roslyn/Services/WorkspaceForkApplyService.cs:249` — copy excludes `obj`; `:796` raw restore argv.
- `src/RoslynMcp.Roslyn/Services/RestoreInvocationPlanner.cs:148` — shared plan; root read `:168`.
- `src/RoslynMcp.Roslyn/Services/ForkGraphPreparation.cs:46` — copied-graph evaluation.
- `src/RoslynMcp.Roslyn/Helpers/ProjectMetadataParser.cs` — assets path lookup. [R1-1]
- `tests/RoslynMcp.Tests/Workspace/ForkGraphPreparationTests.cs` — `Validate` callers. [R1-note]
- `tests/RoslynMcp.Tests/Workspace/WorkspaceForkGraphReplayTests.cs`, `tests/RoslynMcp.Tests/Workspace/WorkspaceForkApplyTests.cs:370`

## Acceptance

- [ ] Each relevant source project's nullable package root is captured from source assets before the fork copy; the fork restore uses the shared plan.
- [ ] Platform path identity; one target invocation for uniform roots; dependency-ordered `--no-dependencies` invocations for mixed roots; a missing root emits no `--packages`.
- [ ] One total timeout/cancellation budget covers capture and every invocation; cancellation between invocations launches nothing further.
- [ ] [R1-2] A recorded root physically inside the source tree (including via junction/symlink) maps into the fork; a root outside passes unchanged.
- [ ] [R2] An assets path outside the source root neither refuses the fork nor loses its recorded root (red-first: external intermediate path, fork restores with that `--packages`).
- [ ] [R1-1] A project with no assets path does not refuse the fork and gets no invocation; isolation inspection of all nodes precedes planning.
- [ ] [R1-4] Hidden closure (multi-target; [R2] Source lacks its assets file, Hidden has a recorded root; conditional reference with `AdditionalProperties`) restores in dependency order with its own root and properties, never `-p:TargetFramework`.
- [ ] [R1-4] An expired `RequestDeadline` refuses with zero runner calls, no pool and the preview retained.
- [ ] [R1-note] New refusals carry release-policy before/after wire evidence.
- [ ] Uniform, mixed, missing, in-tree, alias, assets-less, hidden-closure, deadline and [R1-3] cancellation tests: red on base or recorded passing control.

## Evidence

- Split from `restore-fork-reviewed-project-graph` (source trace at 777d1e1a).
