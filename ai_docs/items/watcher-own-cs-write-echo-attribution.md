# watcher-own-cs-write-echo-attribution — Attribute the server's own .cs/.csproj apply writes so their watcher echo is not ExternalEdit

**row:** `watcher-own-cs-write-echo-attribution` · **pri:** `Medium` · **size:** `M`

## Anchors

- `src/RoslynMcp.Roslyn/Services/FileWatcherService.cs`
- `src/RoslynMcp.Roslyn/Services/WorkspaceManager.cs`
- `tests/RoslynMcp.Tests/ExternalEditStalenessTests.cs`

## Acceptance

- [ ] A delayed OS echo of the server's own `.cs`/`.csproj` write outside a reload is attributed Apply, not ExternalEdit, by committed-bytes ownership like the existing `.editorconfig` `_ownedConfigBytes` path; a genuine external edit to the same path with different bytes stays ExternalEdit.
- [ ] ExternalEdit is sticky within a stale window: a later Apply mark never overwrites an earlier ExternalEdit reason (MarkStaleWithReason is last-writer-wins; EnsureFreshForWritePreview can read "apply" while an external edit is pending).
- [ ] FileWatcherService.cs class remarks describe the `.cs` attribution rule.
- Out of scope (done): the mid-reload echo window is closed by `ClearStaleIfLoadInputsUnchanged` (PR 2455): an echo whose content the reload loaded clears.

## Evidence

- Cold review of the epoch fix (reload-clearstale-swallows-midreload-watcher-event): MarkFileChange (FileWatcherService.cs ~577-603) marks every non-.editorconfig event ExternalEdit; with the epoch fix a delayed echo of the server's own apply landing mid-reload now survives the post-load clear and keeps the workspace stale (external-edit) until one more reload. Safe and bounded (write-preview tools refuse until reload; AutoReload reloads once; a reload itself writes nothing watched, so no loop), but spurious.

## Context

- Same-mechanism family as the epoch fix: stale attribution at the watcher. Different mechanism from the post-load clear; ships separately.

## Notes

2026-12-16: the Evidence claim "a reload itself writes nothing watched, so no loop" is false for workspaces with an unresolved analyzer reference; see unresolved-analyzer-strip-reload-loop.

### Saved design (unbuilt plan, 2026-12, code reading only)

Written at `5dfe5bbc`; line numbers have drifted and nothing here was built or run. Re-derive before use. It needs about 35 files, over the file budget, so check in before building. The `restore` stale reason it mentions was removed by PR 2543. Undo writes produce the same echo.

#### Premise: holds (after 2419/2421)
- Root cause 1: `src/RoslynMcp.Roslyn/Services/FileWatcherService.cs:1149-1170` — `RecordChange` checks server ownership only for `.editorconfig`; every other watched event is `ExternalEdit`.
- Root cause 2: same file `:1255-1268` — `MarkStaleWithReason` is last-writer-wins, so `Apply` overwrites a pending `ExternalEdit`.
- Wider than the row: `WorkspaceManager.cs:1371-1381` marks `Apply` right after writing; the write's own echo arrives later and overwrites it with `ExternalEdit`. Not only the mid-reload window. A reload-then-late-echo also re-stales a clean workspace.

#### Instances (server writes of watched files with no ownership), paths under `src/RoslynMcp.Roslyn/Services/`
- `WorkspaceManager.cs:1371` (MSBuildWorkspace writes); `EditService.cs:752,913`
- `DocumentSetPersistenceService.cs:467,558,562,577,697,717,836,848`; `../Helpers/CsprojSemanticEquality.cs:337` (only caller: persistence `:487`)
- `CompositeApplyOrchestrator.cs:189,203,213`; `UndoService.cs:655,668,676,1116,1134`; `ProjectMutationService.cs:579`
- Overflow comparison `FileWatcherService.cs:909-917` goes through `RecordChange`, so it is fixed by the same change.
- Not instances: fork writes (`WorkspaceForkApplyService.cs:913,995`), `obj/`/`bin/`, cache/preview stores.

#### Design
1. `IFileWatcherService.BeginServerWrite(workspaceId)` returns `IServerWriteScope : IDisposable` with `Expect(path, byte[]? bytes)` (null = delete), called before each effect, and `Observe(path)` for writes whose bytes the server does not produce (MSBuildWorkspace `.csproj`). `IWorkspaceManager.BeginServerWrite` forwards to it.
2. While a scope is open (ref-counted), watcher events for that workspace are queued with their observed time. On last dispose: resolve each scoped path's committed state (expected bytes, else read-back), mark `Apply` if anything changed (kept so a failed post-apply reload still leaves the workspace stale), then classify queued events.
3. Event matches committed state (or the unchanged pre-write state) → ignored. Anything else → drop ownership, `ExternalEdit` at the observed time.
4. `_ownedConfigBytes` becomes one ledger of content hashes for all watched files (`.editorconfig` `RunOwnedWrite` keeps its handle transaction). `RecordBaseline` prunes entries whose loaded hash differs.
5. `MarkStaleWithReason` never downgrades `ExternalEdit` until a clear; remove the two now-redundant guards in `RunOwnedWrite`.
6. Docs in code: class remarks, `IFileWatcherService` `MarkStale`/last-writer-wins text, `WorkspaceManager.cs:1374-1380` comment.
- Decision: interface members (compile-enforced, fakes updated). Rejected: `as` cast on `IWorkspaceManager` (silent no-op, a shim); ambient static ledger (cannot keep sibling workspaces separate without hidden context); read-back only (adopts an external edit landing after the server write).
- D6: about 35 files, mostly one-line members in test fakes; 1 new interface type. Required by the design above, needs orchestrator check-in. Not splittable: stickiness alone would pin the own-echo `ExternalEdit`.

#### Red-first tests (`tests/RoslynMcp.Tests/ExternalEditStalenessTests.cs`, using `RaisableWatcherFactory`)
1. Echo of a scoped write → not stale / `Apply`; rows: `.cs`, `.csproj`, BOM UTF-16, delete, event raised inside the scope, event raised after a clear.
2. Different bytes on the same path → `ExternalEdit`; rows: during scope on a scoped path, after dispose, unscoped path during scope.
3. `ExternalEdit` then `Apply` mark keeps `external-edit`.
4. Real flows, fence then assert reason `apply` or clean (never `external-edit`): `apply_text_edit`, document-set apply (add + delete), `apply_composite`, project mutation, `revert_last_apply` (both paths).

#### Commands (from the worktree; `W=node ~/.claude/scripts/validation-gate.mjs --`)
- `W dotnet build RoslynMcp.slnx --nologo`
- `W dotnet test tests/RoslynMcp.Tests/RoslynMcp.Tests.csproj --nologo --filter "FullyQualifiedName~ExternalEditStaleness|FullyQualifiedName~FileWatcherShared|FullyQualifiedName~EditorConfigService|FullyQualifiedName~Undo|FullyQualifiedName~CompositeApplyOrchestrator|FullyQualifiedName~ProjectMutation|FullyQualifiedName~WorkspaceLoadRegistrationCompensation|FullyQualifiedName~AutoReloadCascade|FullyQualifiedName~WorkspaceExecutionGate|FullyQualifiedName~InvalidOperationConstructionRatchetTests"`
- `just verify-changed-format`; `pwsh -NoProfile -File ./eng/verify-changelog-fragments.ps1`

#### Files
- `src/RoslynMcp.Core/Services/IFileWatcherService.cs`
- `src/RoslynMcp.Roslyn/Contracts/IWorkspaceManager.cs`, `Helpers/CsprojSemanticEquality.cs`
- `src/RoslynMcp.Roslyn/Services/`: `FileWatcherService.cs`, `WorkspaceManager.cs`, `EditService.cs`, `DocumentSetPersistenceService.cs`, `CompositeApplyOrchestrator.cs`, `UndoService.cs`, `ProjectMutationService.cs`
- `tests/RoslynMcp.Tests/`: `ExternalEditStalenessTests.cs`, `Benchmarks/WorkspaceReadConcurrencyBenchmark.cs`, `Helpers/{DelegatingWorkspaceManager,FailClosedWorkspaceManagerStub,RecordingWorkspaceManager}.cs`, `Services/GatedCommandExecutorTests.cs`, `TestInfrastructure/TestServiceContainer.cs`, `Workspace/{WorkspaceCachePrewarmTests,WorkspaceForkSourceLifecycleTests}.cs`
- same folder: `AnalyzerShadowLoaderLifecycleTests`, `DiagnosticQueryServiceRegressionTests`, `GateOperationDeadlineTests`, `HardeningBehaviorTests`, `MissingWorkspaceRootRetirementTests`, `PerformanceBehaviorTests`, `PromptSmokeTests`, `ResourceReadWireContractTests`, `SuppressionServiceTests`, `TestCoverageFailureEnvelopeTests`, `TestCoveragePartialCoverletTests`, `TestRunFailureEnvelopeTests`, `WorkspaceCloseDrainTests`, `WorkspaceExecutionGateTests`, `WorkspaceFilePathInferenceWireTests`, `WorkspaceLoadRegistrationCompensationTests`, `WorkspaceReadinessReportTests`, `WorkspaceSupportBundleTests` (all `.cs`)
- `changelog.d/watcher-own-cs-write-echo-attribution.md`

#### Release class
5.x patch, `Fixed`, ADR 0041 Rule 1: same fields and values, `staleReason`/`isStale` become correct. No new refusal: `EnsureFreshForWritePreview` has no production caller, so stickiness refuses nothing new.

#### Changelog
`category: Fixed` — "`workspace_status` no longer reports the server's own `.cs`/project writes as `external-edit`, and a pending external edit is no longer relabelled `apply` by a later server write."

#### Wire plan (stable `workspace_status`, base and change, both protocol eras)
`ROSLYNMCP_ON_STALE=off`, disposable sample-solution copy. A: `apply_text_edit`, wait, `workspace_status` (base `external-edit` expected, change `apply`). B: external write to file X, `apply_text_edit` on file Y, status (change `external-edit`). Capture raw request/response.

#### Row text read differently
Row: echo "attributed Apply ... by committed-bytes ownership like `_ownedConfigBytes`". Plan: a matching echo is ignored (as that path does); `Apply` is recorded by the write scope. Row cites `EnsureFreshForWritePreview` as affected: true only for tests.
