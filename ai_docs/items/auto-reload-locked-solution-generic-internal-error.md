# auto-reload-locked-solution-generic-internal-error — Give an actionable refusal when auto-reload cannot read the solution file

**row:** `auto-reload-locked-solution-generic-internal-error` · **pri:** `Low` · **size:** `S`

## Anchors

- `src/RoslynMcp.Roslyn/Services/WorkspaceExecutionGate.cs:533-568`
- `tests/RoslynMcp.Tests/WorkspaceExecutionGateTests.cs`

## Acceptance

- [ ] A stale workspace whose solution file is locked yields a specific, path-safe error that says what to retry, not `InternalError`; deterministic test.

## Evidence

- Probed 2026-12-23 on base and on the PR 2413 head: locked `.slnx` + stale workspace returns `InternalError`. `ReloadIfStaleAsync` catches only `KeyNotFoundException`. P2, reach L2, origin pre-existing; filed Low (retrying after the lock clears is the workaround).
