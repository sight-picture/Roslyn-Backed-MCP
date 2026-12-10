# msbuild-registration-process-wide-vs-workspace-globaljson — In-process MSBuild stays on the first workspace's SDK for later workspaces with a different global.json pin

**row:** `msbuild-registration-process-wide-vs-workspace-globaljson` · **pri:** `Medium` · **size:** `M` · **verified:** `06f573278f595bad894c1b205b42df806fd3748e` · **deps:** `net10-host-msbuild-locator-sdk-11-workspaces`

## Anchors

- `src/RoslynMcp.Roslyn/MsBuildInitializer.cs:15-33` — one static registration per process (MSBuildLocator can register once).
- `src/RoslynMcp.Roslyn/Services/WorkspaceSessionLoader.cs:50` — registration call on workspace load.

## Acceptance

- [ ] In one server process, a second workspace whose global.json pins a different SDK major than the first gets in-process evaluation (`evaluate_msbuild_property`, `get_msbuild_properties`, restore checks, `RestoreInvocationPlanner`, `ForkGraphPreparation`) that agrees with its BuildHost, or the disagreement is reported on that workspace's default `workspace_load`/`workspace_status` output.
- [ ] A spawned-host test loads two workspaces pinned to different SDK majors and asserts the chosen behaviour.

## Evidence

- Row `net10-host-msbuild-locator-sdk-11-workspaces` (B-P1) anchors the registration at the FIRST loaded workspace's directory; this is the remainder. Probe logs (2026-12-09): `C:/Users/daryl/AppData/Local/Temp/claude/s/450311228699/scratchpad/net11-host-replan/probe-rf-pin10-cwdout.log` vs `C:/Users/daryl/AppData/Local/Temp/claude/s/450311228699/scratchpad/net11-host-replan/probe-wd-pin10-cwdout.log`.
- MSBuildLocator registers one MSBuild per process; the BuildHost honours each workspace's own global.json.
- Impact P2 (in-process MSBuild results disagree with compilation for the later workspace); reach L2 (one server session over repos pinned to different SDK majors); origin pre-existing.
- Depends on `net10-host-msbuild-locator-sdk-11-workspaces` (B-P1 introduces the workspace anchor).
