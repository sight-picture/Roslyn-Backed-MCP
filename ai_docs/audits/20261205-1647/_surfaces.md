# Surface pin — 20261205-1647

| Field | Value |
|---|---|
| Target repo | `D:\Roslyn-Backed-MCP` @ `bc9b64fcd94831fd0a784be26358b4ed7d374da6` |
| Server id | `roslyn-mcp` |
| Stack | C# / .NET 10, `ModelContextProtocol` SDK 2.x, stdio |
| Harness launch | `dotnet run -c Release --project src/RoslynMcp.Host.Stdio` with `ROSLYNMCP_SANCTIONED_ROOTS=<repo>` |
| Harness build version | `5.2.0.0` (assembly from HEAD checkout) |
| Session MCP pin (`user-roslyn`) | `5.2.0+cacf6ec45165def6afb9c6c948f5a102bed53fb4` — **differs from HEAD** |
| Transport | stdio NDJSON |
| Profile | default tiers (`stable` + `experimental`) → 171 tools, 14 resources, 20 prompts |
| Era | **modern-only** (`2026-07-28`); legacy `initialize` rejected (`ai_docs/audits/20261205-1647/raw/010_initialize_legacy.json`) |
| Deep Roslyn harness | Wire contract tests (30 passed); full `/mcp-server-surface-test --full` disposable-worktree apply lane **not** executed this run |