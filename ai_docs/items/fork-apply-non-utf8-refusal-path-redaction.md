# fork-apply-non-utf8-refusal-path-redaction — Remove full server path from BOM-less non-UTF-8 fork replay PublicInvalidOperationException

**row:** `fork-apply-non-utf8-refusal-path-redaction` · **pri:** `Medium` · **size:** `S` · **verified:** `9b003261bd5856ff5bc227734d3a7a817df1f488`

## Anchors

- `src/RoslynMcp.Roslyn/Services/WorkspaceForkApplyService.cs:871-875`
- `tests/RoslynMcp.Tests/Workspace/WorkspaceForkApplyTests.cs`

## Acceptance

- [ ] `WorkspaceForkApplyService` throws a `PublicInvalidOperationException` without interpolating full filesystem `docPath` when refusing BOM-less non-UTF-8 fork replay.
- [ ] Failing-before/passing-after regression test verifies no full server filesystem path appears in the public refusal message.

## Evidence

- Observed in `src/RoslynMcp.Roslyn/Services/WorkspaceForkApplyService.cs:871-875` during `null-filepath-persistence` planning: `PublicInvalidOperationException` interpolates `docPath` verbatim onto the MCP wire. Impact: P2, Reach: L2, Origin: pre-existing.
