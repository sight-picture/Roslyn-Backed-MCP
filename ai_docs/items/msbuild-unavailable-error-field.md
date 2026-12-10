# msbuild-unavailable-error-field — Report a machine with a .NET runtime but no usable SDK on workspace_load

**row:** `msbuild-unavailable-error-field` · **pri:** `Medium` · **size:** `M` · **verified:** `06f573278f595bad894c1b205b42df806fd3748e` · **deps:** `net10-host-msbuild-locator-sdk-11-workspaces`

## Anchors

- `src/RoslynMcp.Roslyn/MsBuildInitializer.cs` — `EnsureInitializedForWorkspaceLoad` (anchored query, fallback query from `AppContext.BaseDirectory`).
- `src/RoslynMcp.Roslyn/Helpers/UnresolvedSdkDiagnostic.cs` — #2307 attach pattern to reuse.
- `src/RoslynMcp.Host.Stdio/Tools/ToolErrorHandler.cs` — InternalError envelope with optional `unresolvedSdk`.
- `docs/product-contract.md` — error-envelope optional fields.

## Acceptance

- [ ] On a machine with a .NET runtime and no usable SDK, `workspace_load` returns its existing error category and message plus an optional `msbuildUnavailable {runtimeVersion, remediation}` field; the existing exception type and message are unchanged.
- [ ] The trigger distinguishes "no usable SDK on the machine" from #2307's unresolvable global.json pin; `unresolvedSdk` keeps winning for a bad pin when an SDK exists; the two never both fire.
- [ ] Handles the case where BOTH the anchored query and the fallback throw (hostfxr_resolve_sdk2 rc=0x8000809b, resolved=null); locator queries are lazy, so enumeration happens inside the try and test fakes throw during enumeration.
- [ ] Remediation text is correct under `DOTNET_ROLL_FORWARD=Minor` (install an SDK whose major is at most the runtime's major, or remove the roll-forward override).
- [ ] Unit tests do not read or write `MsBuildInitializer`'s static once-guard; no absolute path in the field; product-contract line ships in the same PR.
- [ ] A local capture on a runtime-only root shows the field.

## Evidence

- Operator decision 2026-12-09: ship the optional `msbuildUnavailable` field (minor 5.4.x) for the runtime-without-SDK case after #2307.
- Split from row `net10-host-msbuild-locator-sdk-11-workspaces` (plan B-P3, `.worktrees/net11-host.report.md`); depends on its B-P1 (`MsBuildInitializer.EnsureInitializedForWorkspaceLoad`).
- Plan review 2026-12-10: the prior seam never fired for this case because both queries throw; hostfxr probe `resolve.ps1` returned rc=0x8000809b, resolved=null against a root with no `sdk/`.
