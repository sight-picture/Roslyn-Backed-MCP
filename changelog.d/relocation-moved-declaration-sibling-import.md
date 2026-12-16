---
category: Fixed
---

- **Fixed:** `change_type_namespace_preview` now restores the old namespace for a moved declaration that uses a type left behind in it: the new file or same-file block gets `using Old;` (or an enclosing namespace's using), and the previewed solution compiles. Destination types that would silently capture such a reference, and partially qualified names a using cannot restore, now refuse with a binding-preservation message instead of previewing broken code. Silent rebinding is caught only for the references the preview tracks and for compile errors in the moved declaration; an implicit binding (foreach, await, LINQ query syntax, deconstruction, collection-initializer `Add`) that still binds without error after the move, but to a different member, is not detected. Closes `relocation-moved-declaration-sibling-import`.
