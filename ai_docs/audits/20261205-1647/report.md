# MCP surface audit — Roslyn-Backed-MCP

**Run:** `20261205-1647` · **depth:** deep · **backlog:** apply · **bpa:** on  
**Repo:** `bc9b64fcd94831fd0a784be26358b4ed7d374da6`  
**Server:** `roslyn-mcp` modern-only (`2026-07-28`) · harness `5.2.0.0` @ HEAD checkout  
**Rubric:** `spec_revision=2026-07-28`, `last_verified=2026-12-04`, gate **fresh**, 57 rules — pass 34 / fail 2 / n-a 13 / blocked 8  

## Solid

- `server/discover`, unsupported protocol (`-32022`), and missing `_meta` (`-32602`) behave per spec (`raw/001`–`003`).
- Tool inventory 171 / resources 14 / prompts 20 matches `server_info` and README claims; 32 shipped skills on disk.
- Modern cache hints on list endpoints (`ttlMs` / `cacheScope`).
- Wire contract tests: 30/30 pass (`ServerDiscoveryWireTests`, `ToolCallErrorWireContractTests`, `StructuredContentWireContractTests`).
- Valid-args C1 on loaded workspace: `compile_check`, `find_references`, `workspace_health`.

## Findings

| Sev | Check | Title |
|---|---|---|
| Medium | C7 / BP-T-07 | Unknown tool name returns `isError` `InternalError` instead of JSON-RPC `-32602` |
| Low | C5 / BP-M-02 | MCPB `manifest.json` stale (open backlog `mcpb-manifest-stale-or-retire`) |

## Coverage gaps (not findings)

- `/mcp-server-surface-test --full` disposable-worktree apply lane not executed (wire tests + harness C1 only).
- Resource reads, prompt negative probes, cancellation, and full-size response sizing: see `08_mcp_bpa.md` `blocked` rows.
- Cursor session MCP pin (`cacf6ec…`) ≠ audit target HEAD — prefer rebuilding/reinstall before conformance sign-off.

## Check summaries

| File | Summary |
|---|---|
| `01_inventory_mcp.md` | Live counts + capabilities |
| `02_mcp_tools.md` | C1 harness + session probes |
| `03_mcp_resources.md` | Lists captured; reads deferred |
| `04_mcp_prompts.md` | 20 prompts listed |
| `05_mcp_schemas.md` | Schemas + wire tests |
| `06_mcp_manifest.md` | MCPB drift |
| `07_mcp_parity.md` | Doc parity OK; pin drift noted |
| `08_mcp_bpa.md` | Full C7 matrix |

## Backlog

- **Applied:** `unknown-tool-jsonrpc-32602` (unknown tool → JSON-RPC `-32602`).
- **Suppressed duplicate row:** `mcpb-manifest-stale-or-retire` (finding carried in `findings.json` only).