### Fixed

- **MCP wire:** `tools/call` with an unknown tool name now returns JSON-RPC `InvalidParams` (`-32602`) instead of an `isError` `InternalError` tool result, matching BP-T-07 / MCP malformed-request semantics. Closes `unknown-tool-jsonrpc-32602`.

### Maintenance

- **MCPB manifest:** `manifest.json` now sets `tools_generated` and `prompts_generated` instead of a stale eight-tool static list. Closes `mcpb-manifest-stale-or-retire`.