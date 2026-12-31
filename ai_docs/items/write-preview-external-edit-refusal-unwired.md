# write-preview-external-edit-refusal-unwired — Wire or retire the write-preview refusal on external edit

**row:** `write-preview-external-edit-refusal-unwired` · **pri:** `Medium` · **size:** `L`

## Anchors

- `src/RoslynMcp.Roslyn/Services/WorkspaceManager.cs:339` — `EnsureFreshForWritePreview`, no production caller.
- `src/RoslynMcp.Core/Services/IFileWatcherService.cs:61`, `:114` — docs say write previews refuse.
- `src/RoslynMcp.Core/Models/WorkspaceStatusDto.cs:18` — same claim.
- `src/RoslynMcp.Roslyn/Services/WorkspaceExecutionGate.cs:507` — `warn` policy proceeds on a stale workspace.
- `src/RoslynMcp.Roslyn/Services/FileWatcherService.cs:163` — watcher side of the same staleness contract.

## Acceptance

- [ ] Under `ROSLYNMCP_ON_STALE=warn` and `off`, a write preview after an external edit either refuses as documented, or the dead method and the three doc claims are removed with the decision recorded.
- [ ] A new refusal on a stable tool is classified under `docs/release-policy.md` with wire evidence.

## Evidence

- Impact: previews compose against a drifted snapshot while docs promise a refusal, P2. Reach L2 (non-default stale policy). Origin pre-existing. Route: I5.
- `rg EnsureFreshForWritePreview` at `b4e67070`: the definition, tests and an invalid-operation baseline entry; no `src` caller. `CHANGELOG.md:2290` records the wiring as a follow-up.

## Notes

### Size: L because the gate, watcher, manager, DTO docs and interface docs carry one staleness contract and change together.
