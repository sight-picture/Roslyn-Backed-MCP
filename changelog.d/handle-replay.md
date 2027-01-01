---
category: Fixed
---

- **Fixed:** symbol handles for referenced generic types (bound or unbound), keyword types such as `string`, tuple definitions, `System.ValueTuple`, types nested two or more levels deep and unbound source generics such as `typeof(Base<>)` now replay; they previously answered not found or "constructed type identity is invalid". Single-symbol `metadataName` resolution (for example `symbol_info`) and handle replay now select `Outer.Nested` over a generic sibling `Outer.Nested<T>`; `go_to_definition` and `find_references` by name still report both as ambiguous. Handles already issued for referenced generic or keyword types or for `System.ValueTuple` stay failing: request a fresh one. Already-issued handles for referenced types nested two or more levels deep also stay failing. See ADR 0059.
