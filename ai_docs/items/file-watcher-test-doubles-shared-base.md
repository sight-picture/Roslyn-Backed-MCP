# file-watcher-test-doubles-shared-base — Share one IFileWatcherService test double base and retire the test-only ClearStale

**row:** `file-watcher-test-doubles-shared-base` · **pri:** `Low` · **size:** `S`

## Anchors

- `src/RoslynMcp.Roslyn/Services/FileWatcherService.cs`
- `tests/RoslynMcp.Tests/ExternalEditStalenessTests.cs`

## Acceptance

- [ ] The one test caller of `FileWatcherService.ClearStale(string)` uses the production clear method, and the test-only method is removed.

## Evidence

- PR 2050 touched five doubles per interface change; ClearStale(string) kept internal only for FileWatcherClearStaleAwaiterTests.

## Context

- The five doubles share a fixture-interface refactor across five files. Split retirement of ClearStale(string) into a production-and-caller row that can land independently.

## Notes

PR 2453 (merged 2026-12-25) delivered the shared DelegatingFileWatcher test double.
