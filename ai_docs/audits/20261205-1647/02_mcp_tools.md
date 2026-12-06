# 02 — C1 Tools

**Harness (checkout build):** see `raw/004_tools_list.json`, `008_unknown_tool.json`, `009_workspace_load_missing_path.json`.

**Session probes (workspace `85ac469bc591454cabbc355905dffb87` on `RoslynMcp.slnx`):**

| Tool | Args | Result |
|---|---|---|
| `workspace_load` | path to slnx | success — `raw` not duplicated (session capture in report) |
| `compile_check` | workspaceId | success, 0 errors |
| `find_references` | metadataName + limit | success, paginated items |
| `workspace_health` | workspaceId | ready, 0 diagnostics |

**Findings:**

| Severity | Title |
|---|---|
| Medium | Unknown tool name returns `InternalError` `isError` tool result instead of JSON-RPC `-32602` (`008_unknown_tool.json`) |

**Blocked this run:** mutating `*_preview`/`*_apply` round-trips (disposable worktree lane of `/mcp-server-surface-test --full` not executed).

**Fold-in:** `RoslynMcp.Tests` wire suite 30/30 pass (`ToolCallErrorWireContractTests`, `ServerDiscoveryWireTests`, `StructuredContentWireContractTests`).