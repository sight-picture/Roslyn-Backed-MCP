# rename-preview-behaviour-change — Refuse renames that change behaviour

**row:** `rename-preview-behaviour-change` · **pri:** `Critical` · **size:** `S` · **verified:** `b815dd9bdb02314d13ff8c428408f0f13df7a61c`

## Anchors

- `src/RoslynMcp.Roslyn/Services/RefactoringService.cs:79`
- `tests/RoslynMcp.Tests/RenameSummaryModeTests.cs`

## Acceptance

- [ ] A rename that captures another symbol (class member case) or rebinds a record member is refused or disclosed; no preview silently changes program results.
- [ ] Refusal shape on stable `rename_preview` is not a major release (empty previewToken plus guidance).
- [ ] Regression tests fail on old code for both repros.

## Evidence

- P0, L1, pre-existing. Trigger: rename that collides through `Renamer.RenameSymbolAsync`; harm: program result changes (class capture 101 to 200; record member 19 to 99). Reproduced by a session probe on 2026-12-28; probe not committed.
