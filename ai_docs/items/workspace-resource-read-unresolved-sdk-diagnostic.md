# workspace-resource-read-unresolved-sdk-diagnostic — Resource reads that hit the stale auto-reload do not report the unresolved SDK

**row:** `workspace-resource-read-unresolved-sdk-diagnostic` · **pri:** `Medium` · **size:** `S` · **verified:** `a2bec1970f0a5b84f0785660e779ae10d67a71db`

## Anchors

- `src/RoslynMcp.Host.Stdio/Resources/WorkspaceResources.cs:46-52` — resource reads run through the gate, which auto-reloads a stale workspace.
- `src/RoslynMcp.Host.Stdio/Tools/ToolErrorHandler.cs:233-241` — `ExecuteResourceScopeAsync` lets exceptions propagate to the protocol error mapping, which carries no `unresolvedSdk`.
- `src/RoslynMcp.Roslyn/Helpers/UnresolvedSdkDiagnostic.cs` — the validated cause attached to the load failure.

## Acceptance

- [ ] A workspace resource read whose stale auto-reload fails on an unresolvable global.json pin exposes the requested SDK and a corrective diagnostic, as the tool path does, with no absolute path outside what the tool envelope already returns.
- [ ] A wire test covers both protocol eras.
- [ ] Release class decided against `docs/release-policy.md` before changing the protocol error.

## Evidence

- Operator decision 2026-12-09: file only this follow-up to `workspace-load-unresolved-sdk-diagnostic` (PR #2307), which covered tool calls.
- Impact P2 (the failure is generic on this route); reach L2 (a resource read is the first call after the pin changes); origin pre-existing.
