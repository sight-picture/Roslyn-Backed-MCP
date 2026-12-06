# interface-extraction-test-harness-cleanup — Interface extraction test harness cleanup

**row:** `interface-extraction-test-harness-cleanup` · **pri:** `Low` · **size:** `S`

## Anchors

- `tests/RoslynMcp.Tests/InterfaceNullableContextProjectionIntegrationTests.cs`
- `tests/RoslynMcp.Tests/TestInfrastructure/InterfaceRouteTestBase.cs`

## Acceptance

- [ ] The duplicated harness code reuses `InterfaceRouteTestBase`, `StoreCount` no longer reflects over `CompositePreviewStore._entries` (a `Count` member exists), and the `Console.WriteLine` is dropped.

## Evidence

- Row text from PR 2006 follow-up filing. Detail file added 2026-12-05 because the lint requires one for a code-touching row; the premise was not re-derived.
