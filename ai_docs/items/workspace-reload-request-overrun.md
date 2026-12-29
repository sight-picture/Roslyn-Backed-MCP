# workspace-reload-request-overrun — Diagnose late workspace reload cancellation

**row:** `workspace-reload-request-overrun` · **pri:** `Medium` · **size:** `M` · **verified:** `07c651de3ac57af27f8bedb79b36e789b8497fd0`

## Anchors

- `src/RoslynMcp.Roslyn/Services/WorkspaceExecutionGate.cs:119–154` — the load gate starts the request clock and classifies cancellation after the action returns.
- `src/RoslynMcp.Host.Stdio/Tools/ToolErrorHandler.cs:127–132` — request timer, configured duration and elapsed time in the wire result.

## Acceptance

- [ ] Reproduce or rule out delayed cancellation on a loaded workspace with a controlled reload. Record whether delay occurs at admission, workspace loading, publication or teardown.
- [ ] Check the workspace version and readiness after a timed-out request. Preserve correct timer identity and prevent stale, partial or misattributed publication. Preserve stable contract and document any proven external limit.

## Evidence

- L1, origin unknown, P2 I5. During SnipCue recording cleanup remediation, Roslyn MCP 5.5.1 received workspace_reload with autoRestore:false after a wrapped restore. The tool reported: “The Request timer expired after 254.1s (configured for 120.0s). Increase ROSLYNMCP_REQUEST_TIMEOUT_SECONDS if this operation needs more time.”
- The later workspace health check reported version 2, ready and restoreRequired false. The worker verified references before continuing. This is a request overrun, not an untyped timeout diagnostic. The message alone does not identify the delayed phase or prove the timed-out request published the version.
