# ADR 0059 — Make metadata named-type symbol handles replayable

- **Status:** Accepted (2027-01-01)
- **Scope:** `handle-replay`
- **Refines:** [ADR 0045](0045-constructed-named-type-symbol-handle.md) and [ADR 0041](0041-stable-corrections-and-security-exception.md), Rule 1

## Context

A handle for a type without a source position replays by name. The stored name was the C# display string, which is not a CLR metadata name for generic types, keyword types, tuples and types nested two or more levels deep. Those handles were minted and then answered NotFound. `System.ValueTuple` minted a handle that replay refused as invalid. An unbound source generic compared its display with the definition's and answered NotFound. A dotted name without arity could select the generic sibling of a nested type.

## Decision

| Area | Contract |
|---|---|
| Definitions | A metadata named type whose display string is not its CLR name, which is generic, or which is nested two or more levels deep carries the ADR 0045 `ConstructedType` recipe. A tuple definition carries no tuple names. |
| Unbound forms | An unbound metadata generic carries its definition's recipe in a new optional `UnboundType` field. Replay resolves the definition and returns its unbound form. The field excludes `ConstructedType`, `MethodConstructedType` and `MemberIdentity`, type arguments and tuple names. |
| Bytes | This replaces ADR 0045's byte-for-byte clause for definitions and unbound types only where the old handle could not replay. Source handles, members and working metadata handles keep their bytes. |
| Source unbound | Replay by position returns the unbound form when its display matches. No byte change, so already-issued handles replay. |
| Arity | Single-symbol `metadataName` resolution (for example `symbol_info`) and legacy handle replay select the arity-0 nested type over a same-named generic sibling. `go_to_definition` and `find_references` first collect every match by name, so they still report both arities as ambiguous. |
| Candidate lists | Metadata types are deduplicated by display name, because a recipe can differ per target framework. |
| Downgrade | Older servers ignore `UnboundType` and answer NotFound. A flag inside `ConstructedType` would have made them return the definition. |
| Already issued | Handles for metadata generic and keyword types, and for referenced types nested two or more levels deep, stay NotFound, and an issued `System.ValueTuple` handle (`TupleNames: []`) stays refused. Request a fresh handle. |

## Rejected

Writing the CLR metadata name into `MetadataName`:

- It changes the bytes of working handles (nested metadata and source types). Limiting it to broken cases needs the same predicate.
- A name carries no assembly identity, so same-named types from two assemblies stay ambiguous.
- A CLR name cannot express an unbound form, so that still needs its own field.

## Release classification

Rule 1, `Fixed`, minor. The public handle stays an opaque string. Response shapes and error categories are unchanged.

Raw stdio captures, base commit `17ce03c2` against the change, protocols `2025-11-25` and `2026-07-28` (same results), minting and replaying through `symbol_info`:

| Case | Base | Change |
|---|---|---|
| Mint and replay `System.Collections.Generic.List<T>`, `System.String` | NotFound | Resolves |
| Mint and replay `System.ValueTuple` | InvalidArgument | Resolves |
| Replay of a metadata or source `GenericFirst+Nested` handle, issued on base or fresh | `Nested<T>` | `Nested` |
| `metadataName` lookup `GenericFirst.Nested` | `Nested<T>` | `Nested` |
| Source `Base<>` handle minted on base at `typeof(Base<>)` | NotFound | Resolves |
| Source `Base<T>`, `StringBuilder`, `Environment.SpecialFolder`, `GenericFirst+Nested` handle bytes | — | Identical to base |
| Base-issued `List<T>`, `System.String`, `System.ValueTuple` handles | NotFound, NotFound, InvalidArgument | Unchanged |

Unbound metadata forms and types nested two or more levels deep are proved by `ConstructedNamedTypeSymbolHandleTests`, not by these captures.
