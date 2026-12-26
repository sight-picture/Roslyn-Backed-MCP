# MCP Client Tooling Reference

<!-- purpose: How MCP clients connect to this server and policy pointers. -->

Install paths, per-client config files, and compatibility status live in [docs/compatibility.md](../../../docs/compatibility.md). Filesystem boundary setup: [docs/setup.md § Configure the filesystem boundary](../../../docs/setup.md#configure-the-filesystem-boundary). Variable table: [environment-variables.md](../environment-variables.md).

- **Transport:** stdio only. `stdout` is MCP protocol; logs go to `stderr` (see [runtime.md](../../runtime.md)).
- **Machine-readable surface:** `roslyn://server/catalog` (`server_catalog`) and `server_info` — use at session start to align with stable vs experimental tiers.

## Operational checklist

| Check | Action |
|-------|--------|
| Server reachable | `server_info` returns version; `server_catalog` JSON parses. |
| Workspace | `workspace_load` takes `path` (absolute `.sln`/`.slnx`/`.csproj`) and **returns** the `workspaceId`; keep it for scoped calls. |
| Refactors | Preview then apply; do not hand-edit large multi-file changes when a tool exists. |
| Client timeouts | Some clients send **-32001** on long operations; server has its own timeouts — see tool descriptions and [runtime.md](../../runtime.md). |

## Related

- [docs/compatibility.md](../../../docs/compatibility.md) — install paths, client matrix, config snippets
- [docs/setup.md](../../../docs/setup.md) — install, Docker, CI artifacts
- [runtime.md](../../runtime.md) — build/run, Roslyn MCP client policy
