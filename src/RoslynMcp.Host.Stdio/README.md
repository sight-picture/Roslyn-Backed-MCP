<!-- mcp-name: io.github.sight-picture/roslyn-mcp -->

# Roslyn MCP Server (`Darylmcd.RoslynMcp`)

[![CI](https://github.com/sight-picture/Roslyn-Backed-MCP/actions/workflows/ci.yml/badge.svg)](https://github.com/sight-picture/Roslyn-Backed-MCP/actions/workflows/ci.yml)
[![NuGet](https://img.shields.io/nuget/v/Darylmcd.RoslynMcp.svg)](https://www.nuget.org/packages/Darylmcd.RoslynMcp)
[![NuGet Downloads](https://img.shields.io/nuget/dt/Darylmcd.RoslynMcp.svg)](https://www.nuget.org/packages/Darylmcd.RoslynMcp)
[![MCP Registry](https://img.shields.io/badge/MCP%20Registry-listed-blue)](https://registry.modelcontextprotocol.io/)
[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](https://github.com/sight-picture/Roslyn-Backed-MCP/blob/main/LICENSE)

Give Claude Code, Cursor, VS Code, and other MCP coding agents compiler-accurate C# refactoring, semantic navigation, diagnostics, and targeted test execution on real `.sln` / `.slnx` / `.csproj` workspaces — powered by Roslyn and `MSBuildWorkspace`, without Visual Studio.

> Source code, contributing guide, design decisions, and the full audit-driven backlog live on GitHub: **<https://github.com/sight-picture/Roslyn-Backed-MCP>**

## Why This Server?

- **Server-enforced preview → apply safety** — mutating tools never rely on an LLM remembering an optional `preview: true` flag; `*_preview` returns a short-lived token rebased against workspace state, and `*_apply` enforces token validity server-side.
- **Comprehensive semantic surface** — catalog `2026.04` exposes **171 tools** (110 stable / 61 experimental), **14 resources** (9 stable / 5 experimental), and **20 prompts** (all experimental) covering symbol search, call/impact graphs, LCOM4 cohesion, control/data flow, compiler/analyzer diagnostics, targeted `test_run`, and multi-file refactorings.
- **Context-window control (`ROSLYNMCP_TOOL_TIERS=stable`)** — expose the full surface to lazy-loading clients, or set `ROSLYNMCP_TOOL_TIERS=stable` to register only the closed stable workflow for clients that load every tool schema up front.
- **Turnkey Claude Code plugin** — ships **32 bundled agent skills** (`/roslyn-mcp:analyze`, `/roslyn-mcp:refactor`, `/roslyn-mcp:review`, `/roslyn-mcp:test-triage`, and more) plus advisory post-apply hooks that remind the agent to verify compilation.
- **Concurrent read fan-out & ReadyToRun cold start** — overlapping read-only semantic queries run concurrently on a loaded workspace (with `_meta.elapsedMs`, `_meta.queuedMs`, and `_meta.heldMs` on every response), and `PublishReadyToRun` precompiles native code for fast stdio startup.
- **100% local & fail-closed boundary** — no telemetry and no user-code upload; `server_info` makes a best-effort nuget.org latest-version check. Every file operation is validated against your `ROSLYNMCP_SANCTIONED_ROOTS` allowlist.

## Quick Start

Prerequisite: the [.NET 10 SDK](https://dotnet.microsoft.com/download) or later. The server runs automatically on the newest installed .NET runtime (10 or later); set `DOTNET_ROLL_FORWARD=Minor` to pin to .NET 10. On a large solution, `DOTNET_gcServer=1` (server garbage collection, off by default) speeds up compile-heavy calls such as `rename_preview`; do not set it where the managed heap is limited to about 2 GB, because repeated previews can then fail out of memory.

### 1. Install

- **Claude Code Plugin (recommended for Claude Code — no global tool needed):**

  ```text
  /plugin marketplace add sight-picture/Roslyn-Backed-MCP
  /plugin install roslyn-mcp@roslyn-mcp-marketplace
  ```

  Launches the exact release-matched `Darylmcd.RoslynMcp` package through `dnx` with `ROSLYNMCP_SANCTIONED_ROOTS="."`, 32 bundled agent skills, and advisory post-apply hooks that remind the agent to run a compile check after `*_apply` calls (preview-token enforcement itself is server-side). Start Claude Code inside the repository you want to analyze.

- **Global .NET Tool (Cursor, VS Code, Claude Desktop, any stdio MCP client):**

  ```bash
  dotnet tool install -g Darylmcd.RoslynMcp
  ```

  Update later with `dotnet tool update -g Darylmcd.RoslynMcp`. The CLI command is `roslynmcp` (author-prefixed package ID because the unprefixed `RoslynMcp` ID is owned by another publisher on nuget.org).

- **Zero-Install via `dnx` (.NET 10 SDK):**

  ```bash
  dnx Darylmcd.RoslynMcp
  ```

  Pin a specific release for reproducible team setups with `Darylmcd.RoslynMcp@<version>`.

### 2. Configure Your MCP Client

Skip this step if you installed the **Claude Code Plugin** above.

> **Filesystem boundary (`ROSLYNMCP_SANCTIONED_ROOTS`):** Every snippet below sets `"ROSLYNMCP_SANCTIONED_ROOTS": "."`, which scopes file access to the server's working directory (unset is fail-closed). Use an absolute path to pin it, or separate multiple roots with `;` on Windows and `:` on macOS/Linux.

**Claude Code (`.mcp.json`) or Cursor (`.cursor/mcp.json`):**

```json
{
  "mcpServers": {
    "roslyn-mcp": {
      "type": "stdio",
      "command": "roslynmcp",
      "env": { "ROSLYNMCP_SANCTIONED_ROOTS": "." }
    }
  }
}
```

**VS Code (`.vscode/mcp.json`):**

```json
{
  "servers": {
    "roslyn-mcp": {
      "type": "stdio",
      "command": "roslynmcp",
      "env": { "ROSLYNMCP_SANCTIONED_ROOTS": "." }
    }
  }
}
```

**Zero-install `dnx` (no global tool install required):**

```json
{
  "mcpServers": {
    "roslyn-mcp": {
      "type": "stdio",
      "command": "dnx",
      "args": ["Darylmcd.RoslynMcp"],
      "env": { "ROSLYNMCP_SANCTIONED_ROOTS": "." }
    }
  }
}
```

Copy-ready `.mcp.json` templates (including `ROSLYNMCP_TOOL_TIERS=stable` and override examples) live in [`docs/mcp-json-examples/`](https://github.com/sight-picture/Roslyn-Backed-MCP/tree/main/docs/mcp-json-examples).

### 3. Verify

Ask your coding agent:

> "Check `server_info` and load `/path/to/MySolution.slnx` with `workspace_load`."

You should see workspace readiness, project count, and catalog details in one response.

### 4. Try It

- **Safe refactoring:** *"Preview renaming `OrderProcessor` to `OrderHandler` with `rename_preview`, show me the diff, then apply it and run `compile_check`."*
- **Semantic impact + targeted tests:** *"Run `find_references` and `impact_analysis` on `OrderService.SubmitAsync`, then run only the tests covering changed files via `test_related_files` and `test_run`."*
- **Architecture & quality check:** *"Check LCOM4 cohesion and complexity hotspots in `src/MyApp.Core` using `get_cohesion_metrics` and `get_complexity_metrics`."*

## What's in the Box

Use `server_info` and `roslyn://server/catalog` for the authoritative live surface; the families below are a quick orientation:

| Family | Highlights |
|---|---|
| **Workspace** | `workspace_load`, `workspace_status`, `workspace_readiness_report`, `workspace_support_bundle`, `workspace_list`, `project_graph`, source-generated documents — workspace tools default to lean summary/readiness payloads and offer `verbose=true` opt-in on status/load for the full per-project tree. |
| **Symbol navigation** | `find_references`, `find_implementations`, `find_overrides`, `goto_definition`, `symbol_search`, `find_consumers`, `find_type_usages`, `type_hierarchy`, `callers_callees`, `impact_analysis`. Major semantic tools accept a `symbolHandle` from prior search/info calls — pass it instead of file/line to disambiguate overloads and partial classes. |
| **Diagnostics** | `project_diagnostics`, `compile_check` (in-memory, with optional emit validation), `diagnostic_details`, `security_diagnostics`, `nuget_vulnerability_scan`, `list_analyzers`. |
| **Refactoring (preview / apply)** | `rename_*`, `extract_interface_*`, `extract_type_*`, `move_type_to_file_*`, `bulk_replace_type_*`, `code_fix_*`, `fix_all_*`, `format_document_*`, `organize_usings_*`, `split_class_*`, dead-code removal. |
| **Build / test** | `build_workspace`, `build_project`, `test_discover`, `test_run`, `test_related`, `test_related_files`, `test_coverage`. |
| **Cohesion / complexity** | `get_cohesion_metrics` (LCOM4, source-gen aware), `get_complexity_metrics`, `find_unused_symbols`, `find_type_mutations` (with `MutationScopes` for IO/Network/Process/Database side effects; compound mutations report every applicable scope). |
| **Flow analysis** | `analyze_data_flow`, `analyze_control_flow` — supports both statement-bodied and `=> expr` expression-bodied members. |
| **Snippets / scripting** | `analyze_snippet`, `evaluate_csharp` (with configurable script timeout). |
| **Resources** | `roslyn://server/catalog`, `roslyn://workspaces`, `roslyn://workspace/{id}/status` (lean summary defaults; `/verbose` siblings for full payloads), `roslyn://workspace/{id}/projects`, `roslyn://workspace/{id}/diagnostics`, `roslyn://workspace/{id}/file/{filePath}`. |

Every reader and writer response carries `_meta.elapsedMs`, `_meta.queuedMs`, and `_meta.heldMs` so concurrency audits can compute speedup ratios from inside the agent loop without external instrumentation.

## Configuration

Apart from `ROSLYNMCP_SANCTIONED_ROOTS` (empty default = deny all path access; see above), all operational settings are **optional** `ROSLYNMCP_*` environment variables with compiled-in defaults. Override them in a project-scope `.mcp.json` (see [`with-overrides.mcp.json`](https://github.com/sight-picture/Roslyn-Backed-MCP/blob/main/docs/mcp-json-examples/with-overrides.mcp.json)) or your client's MCP config:

| Variable | Default | Purpose |
|---|---|---|
| `ROSLYNMCP_SANCTIONED_ROOTS` | empty | Required filesystem boundary (`;` Windows, `:` macOS/Linux; `.` scopes to working directory) |
| `ROSLYNMCP_TOOL_TIERS` | `stable,experimental` | Surface tiers to register; set to `stable` for non-deferring clients |
| `ROSLYNMCP_ON_STALE` | `auto-reload` | Behavior when files change on disk (`auto-reload`, `warn`, `off`) |
| `ROSLYNMCP_MAX_WORKSPACES` | `16` | Maximum concurrent workspace sessions |
| `ROSLYNMCP_REQUEST_TIMEOUT_SECONDS` | `120` | Per-request timeout |
| `ROSLYNMCP_BUILD_TIMEOUT_SECONDS` | `300` | Build operation timeout |
| `ROSLYNMCP_TEST_TIMEOUT_SECONDS` | `600` | Test run timeout |
| `ROSLYNMCP_RESTORE_TIMEOUT_SECONDS` | `90` | `workspace_load`/`workspace_reload` `autoRestore` budget |
| `ROSLYNMCP_OBSERVABILITY_SINK` | `file` | Diagnostics sink: bounded local JSON-lines (`file`), `stderr`, or `disabled` |

See [docs/setup.md#environment-variables](https://github.com/sight-picture/Roslyn-Backed-MCP/blob/main/docs/setup.md#environment-variables) and the [full 37-variable reference](https://github.com/sight-picture/Roslyn-Backed-MCP/blob/main/ai_docs/references/environment-variables.md) for preview store limits, rate limiting, script-worker watchdogs, fork TTLs, and log rotation.

## Security

**This server executes MSBuild evaluation when loading `.sln` and `.csproj` files.** MSBuild project files can contain arbitrary build targets, tasks, and imports that run native code during evaluation:

- **Only load solutions you trust.** A malicious `.csproj` can execute arbitrary code with the permissions of the server process.
- **Run in a sandbox for untrusted code.** If you need to analyze untrusted repositories, run the server inside a container, VM, or other isolation boundary.
- Path validation is enforced solely against the operator-configured `ROSLYNMCP_SANCTIONED_ROOTS` boundary (client-advertised MCP Roots are ignored; run one server process per trust context for per-workspace isolation), including symlink/junction resolution — but this is defense-in-depth, not a substitute for trusting the workspace content.

See [SECURITY.md](https://github.com/sight-picture/Roslyn-Backed-MCP/blob/main/SECURITY.md) for the vulnerability disclosure policy.

## Privacy

This server runs entirely on your local machine and does not transmit or store telemetry, analytics, or personal data.

- **Data processed:** `.sln`, `.csproj`, and `.cs` files from workspaces you explicitly load. All analysis happens in-process via Roslyn.
- **Network access:** Best-effort GET to api.nuget.org for the latest published version when `server_info` runs. No telemetry and no user-code upload. `dotnet build` / `dotnet test` child processes may download NuGet packages as part of normal SDK behavior.
- **Data retention:** Workspace state is in-memory only; preview tokens expire after 5 minutes. On disk the server writes a small `host-process.json` metadata file (previous-process PID, exit time and recycle reason) and, by default, a bounded diagnostic log, both under `%LOCALAPPDATA%\roslyn-mcp` on Windows or `$XDG_STATE_HOME/roslyn-mcp` elsewhere, plus the optional preview-persist directory when `ROSLYNMCP_PREVIEW_PERSIST_DIR` is set.
- **Logging:** Operational logs use local stderr and never the MCP protocol stream. `ROSLYNMCP_OBSERVABILITY_SINK=stderr` unexpected-failure events contain only correlation, exception-type topology, and stack-frame counts; exception messages and user-code content are excluded.
- **Default file sink:** unless `ROSLYNMCP_OBSERVABILITY_SINK=disabled` is set, the server writes bounded, rotated JSON-lines files (at most ~20 MiB per running host; finished-host files pruned by age and a 64 MiB total cap) under `%LOCALAPPDATA%\roslyn-mcp\logs` (Windows) or `$XDG_STATE_HOME/roslyn-mcp/logs`. Set `ROSLYNMCP_OBSERVABILITY_SINK=disabled` to opt out.
- **Third-party sharing:** No telemetry and no user-code upload. The only server-initiated network call is the best-effort nuget.org latest-version check on `server_info`.

## Cross-platform notes

Runs on Windows, macOS, and Linux wherever the .NET 10 SDK or a later SDK is available.

- **MSBuild locator:** Uses `Microsoft.Build.Locator` to find the SDK. On Linux/macOS, ensure `dotnet` is on `PATH` or set `DOTNET_ROOT`.
- **File watchers:** `FileSystemWatcher` reliability varies by OS and filesystem. NFS and some container-mounted volumes may not emit change events.
- **Process management:** `dotnet build` and `dotnet test` child processes use `Process.Kill(entireProcessTree: true)` on cancellation, which requires `SIGKILL` support on Unix (available on all modern distributions).
- **Symlinks:** Path validation resolves symlinks and junctions before comparison; behavior varies between NTFS junctions on Windows and POSIX symlinks on Unix.

## Links

- **Source code, contributing, design notes:** <https://github.com/sight-picture/Roslyn-Backed-MCP>
- **Plugin setup & skill catalogue:** <https://github.com/sight-picture/Roslyn-Backed-MCP/blob/main/docs/setup.md#claude-code-plugin>
- **Bug reports & feature requests:** <https://github.com/sight-picture/Roslyn-Backed-MCP/issues>
- **Changelog:** <https://github.com/sight-picture/Roslyn-Backed-MCP/blob/main/CHANGELOG.md>
- **Security disclosure:** <https://github.com/sight-picture/Roslyn-Backed-MCP/blob/main/SECURITY.md>

## License

MIT — see [LICENSE](https://github.com/sight-picture/Roslyn-Backed-MCP/blob/main/LICENSE).
