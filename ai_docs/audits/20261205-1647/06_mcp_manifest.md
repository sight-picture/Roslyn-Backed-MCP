# 06 — C5 Manifest

`manifest.json` at repo root:

| Check | Result |
|---|---|
| MCPB spec | Field-valid against MANIFEST.md **0.3** (no validator installed) |
| Shipped in plugin | Present in plugin payload; **not** loaded by Claude Code (`docs/release-policy.md`) |
| Live parity | **Fail** — 8 tools listed, 0 prompts; live 171 / 20; `tools_generated` absent |
| Runtime | `server.type: binary` + `entry_point: RoslynMcp.Host.Stdio` is not a bundle path; `mcp_config.command: roslynmcp` |

Existing backlog: `mcpb-manifest-stale-or-retire` (suppress duplicate row).