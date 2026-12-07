# fork-load-native-failure-diagnostic-discarded — Surface the native diagnostic behind a failed retained-fork load

**row:** `fork-load-native-failure-diagnostic-discarded` · **pri:** `Medium` · **size:** `S` · **verified:** `ef0e07834a12c7b764f3036e92944524265e6883`

## Anchors

- `src/RoslynMcp.Roslyn/Services/WorkspaceSessionLoader.cs:88-125` — the failed handler only counts native `Failure` diagnostics; the throw carries no message text.
- `tests/RoslynMcp.Tests/Workspace/ForkStorageLockOrderTests.cs:24` — `ActualReload_CanFinishBeforeCopyOrDuringForkLoad`, built with `NullLogger`.

## Acceptance

- [ ] A failed retained-fork load records each counted native diagnostic where an operator and a test can read it, without adding paths or detail to the client-facing envelope.
- [ ] Use that record to identify why the reload in `ActualReload_CanFinishBeforeCopyOrDuringForkLoad (False)` failed on windows-hosted, and fix the cause.

## Evidence

- Run 47833155459 (PR 2299, 2026-12-07), leg `windows-hosted-6-of-6`: `Failed: 1, Passed: 1434`. Error: "The retained fork could not be loaded without native build errors." from `WorkspaceManager.ReloadAsync`. Not a timeout (12 s).
- P2, L2, origin unknown. PR 2299 changes test files unrelated to this path. The class passed 2/2 locally on base `ef0e0783`, so the failure is not reproduced.
- `full-suite-load-sensitive-timeout-family` lists the same test for `TimeoutException`; this symptom is different.
