# ADR 0058 — `split_service_with_di_preview`: the facade creates its partitions

- **Status:** Accepted (2026-12-29)
- **Deciders:** repository maintainers; the operator chose this shape (2026-12-29)
- **Scope:** `split_service_with_di_preview` (experimental). No stable tool changes, `apply_composite` included
- **Supersedes:** nothing
- **Superseded by:** nothing

## Context

The facade took the partitions as constructor parameters and the preview rewrote DI registrations to
add them. Direct `new Service(...)` callers and factory registrations stopped compiling, and a
dependency used by two owners was resolved once per owner, so a transient or scoped registration gave
each owner a different instance.

## Decision

1. The facade keeps the source constructor's signature, attributes, accessibility and statement order.
   Without a source constructor, each partition field is created by its initializer (a struct also gets
   an explicit parameterless constructor).
2. A constructor value a partition needs is evaluated once into a local of the field's declared type.
   The partitions are created from those locals after every original statement has run.
3. A partition constructor is `internal`; only the facade calls it.
4. DI registrations are not read or edited. The `hostRegistrationFile` parameter is removed.
5. A migrated field whose type names a nested type of the source type is refused.
6. A constructor copy value that names a field the facade drops or a listed method is refused, as is a
   constructor containing preprocessor conditional directives.

## Compatibility

| Area | Effect |
|---|---|
| Tool name, response shape | Unchanged |
| Input schema | `hostRegistrationFile` removed; a caller that still sends it is not refused |
| Generated code | Facade constructor unchanged for callers; partitions are not DI services |
| Previously generated code | Unaffected; it keeps its partition registrations |
| `warnings` | No longer emitted by this tool |
| Release class | Minor with a release note: the tool is experimental ([release policy](../release-policy.md)) |

The split-service `warnings` text in [ADR 0053](0053-out-of-root-inputs-skipped-with-warning.md) and the
release policy's out-of-root exception no longer exists for this tool; both stay as history.

## Migration

Drop `hostRegistrationFile`. Do not add partition registrations by hand; the existing registration of
the facade is enough.
