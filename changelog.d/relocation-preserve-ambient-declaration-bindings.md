---
category: Fixed
---

- `change_type_namespace_preview` now keeps the moved declaration bound to its original types. A same-named type in the destination namespace no longer blocks the move: the affected name is qualified with its original namespace. Calls the compiler makes without a written name (`foreach`, `await`, deconstruction, positional patterns, query clauses, collection construction, `fixed`, extension operators) are now verified, so the preview refuses instead of silently rebinding them to a destination extension, and a consumer that reached a moved extension class through such a call keeps its binding (`relocation-preserve-ambient-declaration-bindings`).
