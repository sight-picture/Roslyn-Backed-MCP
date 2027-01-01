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
5. Ownership comes from bound symbols; member bodies are not rewritten. A private member only one
   partition uses moves to it (methods, fields, properties, events, nested types). Shared exceptions:

   | Member | Treatment |
   |---|---|
   | readonly instance field without an initializer | each owning partition gets a `private readonly` copy fed by the same constructor value |
   | const, const chains included | declaration copied to each owner |
   | non-private listed method used by the facade | the forwarding stub |

6. No code that runs before the partitions exist may need one: a constructor copy value that reaches,
   through any member, a listed method or a dropped member is refused, as is an override reaching a
   listed method when the source has a constructor and a base class. A constructor containing
   preprocessor conditional directives is refused.
7. Refused without a preview token:

   | Refusal |
   |---|
   | a private member two groups use (other than the exceptions above) |
   | a partition using a member that stays on the facade, another partition's listed method, or an inherited or outer-type member |
   | a listed private method used outside its group |
   | a listed method taken as a delegate on both sides |
   | `this` or `base` other than `this.<owned member>`; source members reached through the type name or another instance |
   | a `virtual`, `abstract` or `override` listed method, or an explicit interface implementation |
   | a non-private listed method that is `static` or takes `__arglist` |
   | moved mutable state when the source is a struct or calls `MemberwiseClone` (source-declared base types included) |
   | records, interfaces, static or generic source types |
   | disabled `#if` text inside the type, unless its whole chain is inside one method, constructor, accessor or arrow body and the text names no member of the type, its bases or containing types, and no `this`/`base` |

8. Before a token exists the pending files are compiled, and every name in a moved member must bind as it
   did in the source type.

## Compatibility

| Area | Effect |
|---|---|
| Tool name, response shape | Unchanged |
| Input schema | `hostRegistrationFile` removed; a caller that still sends it is not refused |
| Generated code | Facade constructor unchanged for callers; partitions are not DI services |
| Previously generated code | Unaffected; it keeps its partition registrations |
| `warnings` | No longer emitted by this tool |
| Accepted requests | Some previously accepted requests are now refused (decisions 6 to 8), records among them |
| Release class | Minor with a release note: the tool is experimental ([release policy](../release-policy.md)) |

The split-service `warnings` text in [ADR 0053](0053-out-of-root-inputs-skipped-with-warning.md) and the
release policy's out-of-root exception no longer exists for this tool; both stay as history.

## Residuals

| Not preserved or not detected |
|---|
| A derived class or a metadata base class that calls `MemberwiseClone` shares moved state |
| An external `-=` cannot remove a handler that moved code subscribed |
| Listed-method and class attributes do not apply to the moved bodies |
| `Delegate.Target` of a delegate taken inside one group is the partition |
| Caller-info values, stack traces, reflection over private names, and initializer order can differ |

## Migration

Drop `hostRegistrationFile`. Do not add partition registrations by hand; the existing registration of
the facade is enough. For a refused split, move the coupled members into one partition or remove the
coupling first.
