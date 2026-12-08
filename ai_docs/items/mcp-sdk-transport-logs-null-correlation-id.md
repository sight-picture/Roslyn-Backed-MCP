# mcp-sdk-transport-logs-null-correlation-id — MCP SDK JSONL logs lack correlationId on early transport events

**row:** `mcp-sdk-transport-logs-null-correlation-id` · **pri:** `Low` · **size:** `L` · **verified:** `e3af52090fbabff28b25b12200237dcb3668b3b7`

## Context

Correlation scope is wired through host stdio startup, logging filters, and tool dispatch; a fix may touch several of those files together.

## Anchors

- `src/RoslynMcp.Host.Stdio/Diagnostics/JsonLinesFileLoggerProvider.cs`
- `src/RoslynMcp.Host.Stdio/` (tool filter / correlation scope ordering)

## Acceptance

- [ ] JSONL records for MCP SDK transport categories include `correlationId` when a tool request is in flight, or the limitation is documented in operator observability docs with a tracked SDK/filter ordering fix.

## Evidence

- Filed from `logging-info-observations` triage (bulk-low-host / PR #2302) — logging audit 20260930-1340 observation (1).
