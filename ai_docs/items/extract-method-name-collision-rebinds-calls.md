# extract-method-name-collision-rebinds-calls — Refuse extract_method names that rebind calls

**row:** `extract-method-name-collision-rebinds-calls` · **pri:** `High` · **size:** `S` · **verified:** `32ea454ac03cc0df40a93116b2305983a5122ad1`

## Anchors

- `src/RoslynMcp.Roslyn/Services/ExtractMethodService.cs:539` — the new method takes `methodName`; no lookup checks for an existing member.
- `src/RoslynMcp.Roslyn/Helpers/ExtractMethodSafety.cs:451` — the gate reports only new errors and nullable-range warnings.
- `src/RoslynMcp.Roslyn/Services/ExtractMethodService.cs:987` — the shared-expression route already refuses a taken name; extract_method does not call it.

## Acceptance

- [ ] A selection calling `Foo(x)` (bound to `Foo(long)`, `int x`) extracted as `Foo` is refused before a token is stored.
- [ ] An existing caller elsewhere in the type cannot silently rebind to the new overload.
- [ ] An unused name still previews.

## Evidence

- Trigger: `methodName` equals an existing method with a different but applicable signature. Harm: the moved call binds to the new method (recursion) or other callers rebind, and it compiles. Stable tool. P0, L2, origin pre-existing, I-row I3. By reading, not reproduced.
