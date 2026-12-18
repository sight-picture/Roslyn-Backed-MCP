# di-registrations-typeof-single-factory-keyed — Handle 1-arg, factory, and keyed typeof DI registrations

**row:** `di-registrations-typeof-single-factory-keyed` · **pri:** `Medium` · **size:** `S` · **verified:** `9b003261bd5856ff5bc227734d3a7a817df1f488`

## Anchors

- `src/RoslynMcp.Roslyn/Services/DiRegistrationService.cs:474-502`
- `tests/RoslynMcp.Tests/CompositeSplitServiceDiPreviewTests.cs`

## Acceptance

- [ ] `DiRegistrationService.TryGetDiTypesFromTypeOfArguments` resolves 1-arg `AddScoped(typeof(Foo))`, `typeof` + factory, and keyed `AddKeyedScoped(typeof(IFoo), "key", typeof(Foo))` without emitting `"unknown"`.
- [ ] Failing-before/passing-after unit and dual-era (`2025-11-25`, `2026-07-28`) raw-wire tests on `get_di_registrations` confirm service/implementation types and override-chain detection (`:663`).

## Evidence

- Observed in `src/RoslynMcp.Roslyn/Services/DiRegistrationService.cs:474-502` during `di-registration-syntax` remediation: requires `>= 2` `TypeOfExpressionSyntax` arguments, leaving 1-arg, factory, and keyed `typeof` registrations as `"unknown"`. Impact: P2, Reach: L1, Origin: pre-existing.
