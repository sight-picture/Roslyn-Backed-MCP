# test-operation-entry-observation-companions — Race test admission against its owned operation

**row:** `test-operation-entry-observation-companions` · **pri:** `Medium` · **size:** `L` · **verified:** `bae0f4e6467cde7738fde2560f6296a3b44f2084`

## Anchors

- `tests/RoslynMcp.Tests/WorkspaceExecutionGateTests.cs:379`
- `tests/RoslynMcp.Tests/GateOperationDeadlineTests.cs:121`
- `tests/RoslynMcp.Tests/DependencyBoundaryLoggingTests.cs:177`
- `tests/RoslynMcp.Tests/AnalyzerShadowLoaderLifecycleTests.cs:743`
- `tests/RoslynMcp.Tests/Workspace/WorkspaceForkApplyTests.cs:203`
- `tests/RoslynMcp.Tests/WorkspaceValidationVerdictTests.cs:298`

## Acceptance

- [ ] Re-derive observers waiting on an entry signal while the real operation may already have ended, and split independent fixture owners before implementing. Preserve original deadlines, cancellation, exclusion, ownership, and disposition assertions.
- [ ] Use causal pre-entry operation fault/cancel controls. Report the actual operation outcome, release and settle every independently started owner, and preserve primary/cleanup evidence. Keep analyzers and fixture files alive until real owners finish.

## Evidence

- L1–L2, pre-existing, P2. At `bfb8ab63bdce9ea6840fc4792b14275673a63b0a`, comparable waits remain in WorkspaceExecutionGateTests at lines 159, 379, 393, 422, 461, 502, 552, 612, 699, 1501, 1539, 1573, 1885 and 1931. The existing owner helper at 1825–1852 can only run its cleanup after the body returns. In a pre-entry fault, observing the signal alone can hang, produce a diagnostic timeout, or replace the actual operation failure.
- GateOperationDeadlineTests uses repeated ten-second signal waits, including the held runner path 121–132. DependencyBoundaryLoggingTests:177–182,223–227 uses an unbounded signal await on its real command executor. AnalyzerShadowLoaderLifecycleTests:743–780 may enter disposal with an admitted noncooperative read. WorkspaceForkApplyTests:203–204,245,255–256 and WorkspaceValidationVerdictTests:298 have narrower phase-specific copies alongside existing cleanup protections. Source qualification only; no regression was run for these owners.
- `performance-behavior-test-operation-ownership` owns the separate PerformanceBehaviorTests fixture operations. Previously closed fixture rows fixed cleanup after waiter expiry or paired observation after task faults. This row owns entry waits that can hide the underlying task outcome before the existing cleanup is reached.
