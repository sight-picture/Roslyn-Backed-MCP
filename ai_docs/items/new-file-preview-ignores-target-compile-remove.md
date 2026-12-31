# new-file-preview-ignores-target-compile-remove — Refuse new-file previews whose path a build target removes from Compile

**row:** `new-file-preview-ignores-target-compile-remove` · **pri:** `Medium` · **size:** `S` · **verified:** `e5fe8548f1f0f92eb2de7e842d79ed746a19e008` · **deps:** `new-file-coverage-ignores-target-added-compile-items`

## Anchors

- `src/RoslynMcp.Roslyn/Helpers/MsBuildMetadataHelper.cs` (`CompileItemsWouldIncludeCore`)

## Acceptance

- [ ] A literal or wildcard `Compile Remove` of the new path in a build target refuses the preview; a target that removes and re-adds through its own `PropertyGroup` still previews. Red-first test.

## Evidence

- `MsBuildMetadataHelper.cs` `CompileItemsWouldIncludeCore` returns covered from evaluated items alone (`pending.Length == 0`), so a target-level Remove of the new path is never read. Call path only; not reproduced by the plan reviewer.
- Impact P1 (the file stays on disk; the build omits it). Reach L2 (plan review). Origin pre-existing.
- A 5.x refusal is allowed: `docs/release-policy.md`, 2026-12-23 ruling.
