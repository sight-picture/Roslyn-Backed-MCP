# rehydrate-warning-logs-exception-message — Evicted-workspace rehydrate warning writes the exception message to logs

**row:** `rehydrate-warning-logs-exception-message` · **pri:** `Medium` · **size:** `S` · **verified:** `06f573278f595bad894c1b205b42df806fd3748e`

## Anchors

- `src/RoslynMcp.Host.Stdio/Tools/ToolDispatch.cs:765-774` — `LogWarning(ex, "... {ExceptionType}: {ExceptionMessage}", ..., ex.Message)` when rehydrating an evicted workspace fails.
- `docs/stdio-client-integration.md:55` — public contract: exception messages and stack text are never written.
- `src/RoslynMcp.Host.Stdio/Diagnostics/JsonLinesFileLoggerProvider.cs:9-10` — provider rule.

## Acceptance

- [ ] The rehydrate failure warning carries no exception message text (type name only, as event 1001 does), on stderr and in the JSON-lines file sink.
- [ ] A test asserts the logged record excludes the exception message for a failing rehydrate.
- [ ] Sweep: every other `LogX(..., ex.Message ...)` in `src/` is listed with file:line and fixed under the same contract.

## Evidence

- Found by cold implementation review of PR B-P1 (row `net10-host-msbuild-locator-sdk-11-workspaces`) on 2026-12-10, which fixed the same mechanism in its own new warning.
- Impact P2 (path and environment details can reach the default-on log file, against the published contract); reach L2 (a workspace evicted then failing to reload); origin pre-existing.
