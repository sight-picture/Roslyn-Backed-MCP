# unknown-tool-jsonrpc-32602 — BP-T-07 unknown tool wire shape

**row:** `unknown-tool-jsonrpc-32602` · **pri:** `Medium` · **size:** `M` · **verified:** `bc9b64fcd94831fd0a784be26358b4ed7d374da6`

## Anchors

- `src/RoslynMcp.Host.Stdio/Middleware/StructuredCallToolFilter.cs`
- `ai_docs/audits/20261205-1647/raw/008_unknown_tool.json`

## Acceptance

- [ ] Unknown tool names on modern `2026-07-28` stdio return JSON-RPC `-32602`, not `isError` `InternalError`
- [ ] Hermetic wire regression locks the shape
- [ ] Audit harness `008_unknown_tool.json` passes on rerun

## Evidence

- `ai_docs/audits/20261205-1647/raw/008_unknown_tool.json` — tools/call `definitely_not_a_roslyn_tool_xyz` → `isError` `InternalError`
- `ai_docs/audits/20261205-1647/08_mcp_bpa.md` — BP-T-07 fail
