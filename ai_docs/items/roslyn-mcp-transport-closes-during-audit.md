# roslyn-mcp-transport-closes-during-audit — MCP transport closes during audit

**row:** `roslyn-mcp-transport-closes-during-audit` · **pri:** `Medium` · **size:** `S`

## Anchors

- `src/RoslynMcp.Host.Stdio/Program.cs`
- `tests/RoslynMcp.Tests/HostShutdownLifecycleTests.cs`

## Acceptance

- [ ] Reproduce or isolate the stdio transport closure after loading the solution and running sustained semantic reads; capture process-exit and server diagnostics without leaking source or secrets.
- [ ] Correct the owning shutdown, lifetime, or client-boundary fault when proven; add a regression for that mechanism.
- [ ] Verify `server_info` or `server_heartbeat` remains available, or returns a deliberate recoverable error, after the same workload.

## Evidence

- 2026-11-05 live session: server_info succeeded, workspace_load for `D:/Roslyn-Backed-MCP/RoslynMcp.slnx` reached ready, and semantic source calls worked before later `get_source_text` failed with `tool call error ... Caused by: Transport closed`. A repeat `server_info` and separate heartbeat returned the same transport error. The cause was not established.
- A prior `RateLimited` response was an expected 120/60 s execution gate and was not counted as this defect.

## Notes

2026-12-10 recurrence (L0, unknown origin, P2, I5): root Codex agent server_info and workspace_list both returned tool call failed / Caused by: Transport closed while deferred tools remained advertised. A worker continued successful semantic preview/apply/compile operations; a diagnostic subagent independently received server_heartbeat ready, PID 50012, two workspaces, started 2026-12-10T22:25:22.1659770+00:00. The process remained alive. Registration command was roslynmcp with no args. No restart occurred. Root used a file-read fallback. No server-wide outage, process exit, or causal attribution is established; metadata-only logs had no transport-disconnect event. Earlier UnexpectedFailure events at 22:29:55Z do not prove causality.

2026-12-26 SnipCue approved-remediation continuation: deferred catalog supplied server_info and server_heartbeat. Both live calls returned tool call failed, Transport closed. No workspace could be loaded. Source inspection plus admitted compiler/test checks used for this continuation. Earlier same-chat probes were live. Owning process and closure time remain unconfirmed.
