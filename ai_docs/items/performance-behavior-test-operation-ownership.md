# performance-behavior-test-operation-ownership — Settle performance fixture operations on failure

**row:** `performance-behavior-test-operation-ownership` · **pri:** `Medium` · **size:** `S`

## Anchors

- `tests/RoslynMcp.Tests/PerformanceBehaviorTests.cs:93–118,136–150,221–239`
- `tests/RoslynMcp.Tests/WorkspaceExecutionGateTests.cs:1825–1852` (existing owned operation pattern)

## Acceptance

- [ ] Observe runner or callback entry alongside the real owned task and within existing deadlines so pre-entry completion or failure cannot leave the admission signal waiting indefinitely.
- [ ] Release and independently settle every started operation on all exits. Preserve primary and cleanup diagnostics and balance both the read callback and build fake active counts on cancellation. Preserve existing real read overlap and build serialization assertions.
- [ ] Reproduce a real pre-entry failure and a failed second entry or assertion after the held first operation entered. Prove the original failure remains visible and every owned task has settled before fixture teardown.

## Evidence

- L1, pre-existing, P2. At `99474fbf79baef179956977650eea2ade9a5d49f`, the read fixture can bypass `releaseFirst` and both joins on wait or assertion failure. The build fixture can await its `FirstInvocationStarted` signal indefinitely when the actual build fails or cancels before the fake is entered. The fake decrement is bypassed on cancellation. Source evidence only, no regression run.
- `timing-test-reaudit-wave` tracks the timeout observations. `test-fixture-primary-cleanup-preservation` tracks workspace close and directory deletion. This row owns the distinct test operation lifetimes.

## Notes

Source screen on `bfb8ab63bdce9ea6840fc4792b14275673a63b0a` found deterministic failure shapes through a disposed real GatedCommandExecutor (already-faulted build before runner entry) and a real WorkspaceExecutionGate rate-limiting the second read while the first is held. No prospective regression was executed. Additional pre-existing same-mechanism test owners are inventoried in `test-operation-entry-observation-companions`. Before selecting, establish a complete combined plan or independently correct fixture slices with their sanctioned remainder and dependency coverage. Keep actual overlap/serialization and all budgets. Test-only scope does not change the stable wire.
