# recording-workspace-manager-narrow-interface — Split narrow IWorkspaceSessions from the RecordingWorkspaceManager double

**row:** `recording-workspace-manager-narrow-interface` · **pri:** `Low` · **size:** `S`

## Anchors

- `tests/RoslynMcp.Tests/Helpers/RecordingWorkspaceManager.cs`

## Acceptance

- [ ] The resolver and gate depend on a narrow session-listing/status interface, and the test double no longer carries `NotSupportedException` members for unrelated operations.

## Evidence

- Row text from PR 2006 follow-up filing. Detail file added 2026-12-05 because the lint requires one for a code-touching row; the premise was not re-derived.
