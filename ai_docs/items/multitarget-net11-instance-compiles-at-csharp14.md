# multitarget-net11-instance-compiles-at-csharp14 — The net11.0 instance of a net10.0;net11.0 project compiles at C# 14 in the workspace

**row:** `multitarget-net11-instance-compiles-at-csharp14` · **pri:** `Medium` · **size:** `M` · **verified:** `06f573278f595bad894c1b205b42df806fd3748e`

## Anchors

- `src/RoslynMcp.Roslyn/Services/WorkspaceSessionLoader.cs:50` — MSBuildWorkspace open; per-target-framework project instances come from the BuildHost.
- `src/RoslynMcp.Roslyn/MsBuildInitializer.cs:22-33` — in-process MSBuild registration.

## Acceptance

- [ ] Identify which layer sets the net11.0 instance's parse options (server, BuildHost, or SDK evaluation).
- [ ] Fix it, or file it upstream with a minimal repro and record the issue here.
- [ ] Regression test: a multi-target fixture's net11.0 instance compiles at the language version `dotnet build` uses.

## Evidence

- 2026-12-09 probes (machine SDKs 10.0.405 + 11.0.101): fixture `fx/fxmulti` (`net10.0;net11.0`). `compile_check` on the net11.0 instance reports `Language version: 14.0` on both the 5.3.0-equivalent host and the roll-forward host; `build_workspace` stdout gives 14.0 for net10.0 and 15.0 for net11.0; the BuildHost loaded SDK 11.0.101 in both runs. Logs: `C:/Users/daryl/AppData/Local/Temp/claude/s/450311228699/scratchpad/net11-host-replan/probe-base-multi.log`, `C:/Users/daryl/AppData/Local/Temp/claude/s/450311228699/scratchpad/net11-host-replan/probe-rf-multi.log`.
- Single-target net11.0 projects compile at 15.0 (row `net10-host-msbuild-locator-sdk-11-workspaces`, ADR 0052 residual).
- Impact P2 (wrong language version for net11 instances: false diagnostics for C# 15 features); reach L1 (projects migrating to net11 by multi-targeting); origin pre-existing.
