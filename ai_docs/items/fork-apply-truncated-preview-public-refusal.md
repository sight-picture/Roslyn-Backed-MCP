# fork-apply-truncated-preview-public-refusal — Throw PublicInvalidOperationException when fork apply refuses a truncated preview

**row:** `fork-apply-truncated-preview-public-refusal` · **pri:** `Medium` · **size:** `S` · **verified:** `9b003261bd5856ff5bc227734d3a7a817df1f488`

## Anchors

- `src/RoslynMcp.Roslyn/Services/WorkspaceForkApplyService.cs:326-329`
- `tests/RoslynMcp.Tests/Workspace/WorkspaceForkApplyTests.cs`

## Acceptance

- [ ] `WorkspaceForkApplyService.RetrieveValidatedPreview` throws a token-free `PublicInvalidOperationException` when `DiffTruncated` is true so `ToolErrorHandler` preserves recovery guidance.
- [ ] Failing-before/passing-after regression test verifies the public recovery guidance reaches the caller.

## Evidence

- Observed in `src/RoslynMcp.Roslyn/Services/WorkspaceForkApplyService.cs:326-329` during `null-filepath-persistence` planning: throws plain `InvalidOperationException`, causing `ToolErrorHandler` to discard recovery guidance. Impact: P2, Reach: L2, Origin: pre-existing.
