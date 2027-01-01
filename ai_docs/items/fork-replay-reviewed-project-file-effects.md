# fork-replay-reviewed-project-file-effects — Replay reviewed project-file effects into the fork

**row:** `fork-replay-reviewed-project-file-effects` · **pri:** `Medium` · **size:** `M` · **verified:** `777d1e1ac961e34c575fab55694386126ee4aec0` · **deps:** `fork-restore-recorded-package-roots`

## Anchors

- `src/RoslynMcp.Roslyn/Services/WorkspaceForkApplyService.cs:242-252` (admission/copy), `:851-964` (document-only replay)
- `src/RoslynMcp.Roslyn/Services/ProjectReferenceMutationRenderer.cs:14` — reuse `PlanAsync`; no copy of it.
- `src/RoslynMcp.Roslyn/Services/CrossProjectRefactoringService.cs:202,224,429,1144` — public producers of reference changes.
- `tests/RoslynMcp.Tests/Workspace/WorkspaceForkGraphReplayTests.cs`, `tests/RoslynMcp.Tests/Workspace/ForkNativeOwnershipTests.cs:132`

## Acceptance

- [ ] The physical project/document plan is prepared under the source writer before the pool or fork is created; [R1-5] fork project bytes equal the renderer output plus the one owned admission Import (`ForkAdmissionMaterial.Install`), preserving reference metadata, Compile items and encoding.
- [ ] Concrete unrepresentable snapshots (renderer refusal, added/removed project, changed project identity/options/analyzer or metadata references, additional/analyzer-config document change, path outside source root, project XML carried as a document) refuse with no copy, no runner call, token retained. Representable reference changes are not refused.
- [ ] Source bytes, version, snapshot token, Undo and later redemption are unchanged, including on failure rollback.
- [ ] Public move-type, extract-interface and dependency-inversion previews are red on base: the fork lacks the reviewed reference.
- [ ] Refusal scenarios red on base or recorded passing controls; landed apply/undo/rebase/diff and fork cases pass. The owned-import-strip test keeps its assertions without replaying project XML as a document.
- [ ] [R1-note] New refusals carry release-policy before/after wire evidence.
- [ ] ADR plus CHANGELOG migration note for refusing previews that carry project XML as a document.

## Evidence

- Split from `restore-fork-reviewed-project-graph`.
- Overlaps the fork-apply clause of `apply-paths-skip-additional-documents` (fork refuses here; that row keeps apply/persist).
