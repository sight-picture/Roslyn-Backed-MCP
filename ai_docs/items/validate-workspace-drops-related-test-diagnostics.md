# validate-workspace-drops-related-test-diagnostics — Report related-test discovery diagnostics from validate_workspace

**row:** `validate-workspace-drops-related-test-diagnostics` · **pri:** `Medium` · **size:** `S` · **verified:** `a88637a741c049878d436f88b9354e302288c160`

## Anchors

- `src/RoslynMcp.Roslyn/Services/WorkspaceValidationService.cs:281-306` — `related.Diagnostics` is never read.

## Acceptance

- [ ] An incomplete related-test discovery is visible in the validate_workspace result and does not report as fully clean.
- [ ] A regression test is seen failing on the current code.

## Evidence

- Source reading on main @9a741cc3, no runtime probe.
- P2, reach L2, origin pre-existing.
