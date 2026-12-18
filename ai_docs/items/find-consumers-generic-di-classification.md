# find-consumers-generic-di-classification — Classify generic DI registrations in find_consumers

**row:** `find-consumers-generic-di-classification` · **pri:** `Medium` · **size:** `S` · **verified:** `9b003261bd5856ff5bc227734d3a7a817df1f488`

## Anchors

- `src/RoslynMcp.Roslyn/Services/ConsumerAnalysisService.cs:170-175`
- `tests/RoslynMcp.Tests/ConsumerAnalysisTests.cs`

## Acceptance

- [ ] `ConsumerAnalysisService.ClassifyDependencyKind` recognizes generic DI registrations (e.g. `services.AddScoped<IService, Impl>()`) by inspecting `GenericNameSyntax.Parent` instead of `typeArgs.Parent is InvocationExpressionSyntax`.
- [ ] Failing-before/passing-after unit and dual-era (`2025-11-25`, `2026-07-28`) raw-wire tests on `find_consumers` confirm `"DIRegistration"` classification.

## Evidence

- Observed in `src/RoslynMcp.Roslyn/Services/ConsumerAnalysisService.cs:170-175` during `di-registration-syntax` remediation: `typeArgs.Parent` is `GenericNameSyntax`, never `InvocationExpressionSyntax`, so generic DI registrations fall through to `"Other"`. Impact: P2, Reach: L0, Origin: pre-existing.
