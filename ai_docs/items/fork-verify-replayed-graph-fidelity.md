# fork-verify-replayed-graph-fidelity — Verify the evaluated fork graph against the reviewed intent

**row:** `fork-verify-replayed-graph-fidelity` · **pri:** `Medium` · **size:** `M` · **verified:** `777d1e1ac961e34c575fab55694386126ee4aec0` · **deps:** `fork-replay-reviewed-project-file-effects`

## Anchors

- `src/RoslynMcp.Roslyn/Services/ForkGraphPreparation.cs:46-140`
- `src/RoslynMcp.Roslyn/Services/RestoreInvocationPlanner.cs:37-146` — reuse `EvaluateGraph`; no new graph walker.
- `src/RoslynMcp.Roslyn/Services/WorkspaceForkApplyService.cs:773-795`
- `tests/RoslynMcp.Tests/Workspace/WorkspaceForkGraphReplayTests.cs`, `tests/RoslynMcp.Tests/Workspace/ForkGraphPreparationTests.cs`

## Acceptance

- [ ] Before any runner call, copied/evaluated contexts, reference items with metadata and Compile inventory per inner build match the reviewed intended graph; source isolation still holds. A mismatch names its category and refuses, with the fork removed and the token retained.
- [ ] Red-first: added document excluded by `DefaultItemExcludes`/`Compile Remove` (single and multi-target), removed document still included by an imported literal item, `ProjectReference` conditioned on `MSBuildProjectDirectory`, contradictory linked-document membership.
- [ ] Passing controls: default items, `EnableDefaultCompileItems=false`, unrelated/inactive `Compile Update`, matching `Link`, agreeing linked owners.
- [ ] No owned BuildHost, compiler certificate or directory-lease machinery.

## Evidence

- Split from `restore-fork-reviewed-project-graph`. Design input (re-derive, do not port): PR 1826 head 0062d60c.

## Notes

- This slice's plan decides how the intended graph is evaluated (in-memory overlay, or the replayed fork checked against renderer output).
