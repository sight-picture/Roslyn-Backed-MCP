# full-suite-load-sensitive-timeout-family — Make the load-sensitive fork, native-build and deadline tests deterministic

**row:** `full-suite-load-sensitive-timeout-family` · **pri:** `Medium` · **size:** `L`

## Anchors

- `tests/RoslynMcp.Tests/Workspace/ForkStorageLockOrderTests.cs`:24 (fork-storage family; other classes listed in Evidence)
- `tests/RoslynMcp.Tests/MissingWorkspaceRootRetirementTests.cs`:27
- `tests/RoslynMcp.Tests/CiRunnerParityContractTests.cs`:477
- `ai_docs/known-flakes.md`

## Acceptance

- [ ] For each test named in Evidence: the failure under a loaded machine is reproduced (e.g. run alongside a second full suite) and the deadline is replaced by a readiness/event wait or justified with a measured bound.
- [ ] A filter-less run with a concurrent load generator is green; known-flakes.md gets entries only per its discipline (dedicated PR, base proof, row id).

## Evidence

- undo-b (PR 2141): full run Failed 12/6741 (TimeoutException after 1-3 min): `ActualReload_CanFinishBeforeCopyOrDuringForkLoad`, `RetainedFork_ProjectFilePreviewReplay_StripsOnlyPreviousOwnedImport`, `ForkStorageAuthorization_PinsCanonicalPathsAndReauthorizesCollision`, `WorkspaceForkApply_TestsDoNotBlockSourceWrite`, `Sweep_ActualPoolWaiter_PreservesRetainedSource`, `UnchangedPreview_NativePackagePreprocessing_PreservesSource`, `CanonicalPool_InsideOrdinarySource_PreservesAuthoredAssetsAcrossGenerations`; all 22 cases pass alone.
- iface-extraction-b (PR 2148): Failed 9/6879 incl. `ValidateGate_ExecutesTheRealAggregateAndRejectsEveryInvalidDependencyAsync` (30 s workflow timeout), `DeletedWorkspaceRoot_RetiresSessionAndRaisesClosedOnce`; 8 pass alone.
- reloc-b (PR 2144): Failed 22 fork-storage cases (ForkNativeOwnership, ForkStorageBoundary, ForkNativeCopyAdmission, ForkNativeBuildOutputAdmission, WorkspaceForkApply, WorkspaceForkDocumentEncoding, WorkspaceForkSourceLifecycle); 74/74 alone.
- file-watcher (PR 2146): Failed 20 deadline/process tests (e.g. `RestoreGraph_PhaseExpiresBeforeGraphWorkStarts_ReportsTimeout`, `NativeBuildHost_LateChild_...`, `VerifyRelease_*` x5); 45/45 alone.
- shared-expr (PR 2142): `NativeCacheVerification_RejectsAnInvalidSignatureAsync` (pwsh probe 17 s under load, 627 ms alone).
- Overlaps: `timing-test-reaudit-wave` (other deadline sites), `missing-root-retirement-provider-dispose-timeout-flake` (ProviderDispose_* only).
- The separate cross-host directory deletion defect was fixed in PR #2235 (commit 127d83c1).

## Context

- Size L: the families span fork storage, native build host and script runners; split per family when picked up.

## Notes

2026-12-05 run 47480794673 (dependabot ModelContextProtocol 2.4.1, head 49c09f4e, attempt 1): windows-hosted-3-of-6 failed NativeCacheVerification_WaitsForAnInProgressWriterAsync (TimeoutException: writer readiness probe timed out after 15 s, phase=output drain, processExited=True) and NativeCacheVerification_ReportsTheBlockedFileAtTheConfiguredDeadlineAsync (deadline probe timed out after 10 s, phase=output drain) in LinuxPowerShellStartupCacheOwnershipTests. Both pass on main and on the bump branch per the orchestrator; unrelated to the SDK. Same load-sensitive wall-clock deadline family.

2026-12-14 #2326 e96947b4 Windows release shard 3/6: NativeCacheVerification_ReportsTheBlockedFileAtTheConfiguredDeadlineAsync timed out in output drain despite child exit at 2.17 s. L1 pre-existing P1, I4 base witness 42fe9ade: unchanged test and PwshScriptRunner.cs:147–150, external ProcessPipeWorkerProbe invoking target with two workers. After locked-file marker occupy one worker, queue the other after 0/400/800 ms, release after 12 s. Results: process-exit timeout, matching output-drain timeout (OS exit 1.33 s, sampled 12.726 s with both readers complete), pass. Starvation sufficient, original load source unknown. Ordinary base shard also failed NativeCacheVerification_WaitsForEveryObservedCandidateAsync and VerifyActionlint_ArchiveWithoutExpectedBinary_FailsClosedAfterSuccessfulExtraction (30 s output drain). Preserve actual process and inherited-pipe deadlines while diagnosing scheduler progress.

L1 pre-existing P1 I4. Windows shard 1/6 bd6db56c timed out 14 PwshScriptRunner cases across ChangelogFragmentRequirementTests, CiRunnerParityContractTests, ReleaseLagGuardTests, ReleaseEvidenceContractTests, ThirdPartyNoticeDriftTests. Class selection changed with static case counts. On 3c090085 the identical class filter passed 1273 with 8 skipped. Under controlled worker growth on that same base (testhost limits 29, 30, 33, 35, 40, original at seconds 0, 55, 90, 120, 150, 165), ChangeRequirement and ValidateGate workflow_dispatch both hit 30s output drain after child exit. Workflow child exited at 0.42s, EOF on both streams at 30.84s, stderr task pending, 34 workers and 25 queued. Stack sampled 21 RandomAccess.ReadAtOffsetAsync frames. This demonstrates susceptibility, not original cause. Six CPU control instead hit a still-running changelog verifier. Preserve real child and inherited pipe deadlines.

Same unchanged 3c090085 base and deadlines, local Windows. Testhost-only contention across EvaluateAsync_InfiniteScript_TerminatesWorkerAndRecoversCapacity, ExtractTypeNestedNamespaceWireTests and Git/workflow fixtures with 24 occupied slots of 29 reproduced the exact MSTest 60s script timeout. Second static WireStaticSrc fixture plus 850ms, original deadlines, 23 occupied slots of 26 with 2 synchronous reads sampled and 13 queued, released after 162s. Reproduced static 2026-07-28 workspace_load request Timeout at 162.8s (120s budget) and workflow aggregate phase=process exit after child exited at 0.403s. Paired 8-CPU and 29–40 worker study also hit Reload_RetiredLeaseDisposeThrows_ReloadCommits_AndLoadLockIsReleased in MSBuild RPC. The stock base passed. Controlled worker contention suffices for these signatures, exact initial trigger unknown. Diagnose pool progress, keep real process deadlines, script cleanup and request cancellation.

2026-12-16 root-guard, local Windows: one ~Fork run at the 150c343b working tree failed UnchangedPreview_NativePackagePreprocessing_PreservesSource (False,False) and ActualReload_CanFinishBeforeCopyOrDuringForkLoad (True) ("retained fork could not be loaded without native build errors"). Base bcde221b and head 584de186 passed 319 of 319. Cause not established.

2026-12-16 workspace-lifecycle full suite at 989e714b content: 5 PowerShell process timeouts of 10 s or 30 s (CiRunnerParity, BreakingVersionGate, ChangelogFragmentRequirement, LinuxPowerShellStartupCache) passed on rerun; not reproduced on base. The original red stands.

2026-12-16: ActionlintGateContractTests Network cases timed out at 120 s with no script output on local Windows: VerifyActionlint_ReleaseUrlFailure_UsesPinnedApiAsset (rewrite-paths merge run; passed alone) and VerifyActionlint_ColdDownloadThenCacheHit_LintsRealWorkflowsAndStaysOfflineOnRerun (workspace-lifecycle open run; not rerun). Hosted validate excludes Network. Cause not established; the red results stand.

2026-12-23 PR #2421 load runs: CanonicalPool_InsideOrdinarySource_PreservesAuthoredAssetsAcrossGenerations hit its own 2-minute CancellationTokenSource (tests/RoslynMcp.Tests/Workspace/ForkStorageBoundaryTests.cs:163) under CPU load: 4 CPUs plus 8 busy loops, base 009ca3cc 1 of 12 cases, interleaved A/B with the PR 5/6 pass on both sides. Every failure was OperationCanceled/TaskCanceled, not an assertion. P2, reach L2, pre-existing (I5).
