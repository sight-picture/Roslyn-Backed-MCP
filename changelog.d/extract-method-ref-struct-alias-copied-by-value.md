---
category: Fixed
---

- **Fixed:** `extract_method_preview` now passes a local or parameter by reference when a reference or pointer to its storage is kept elsewhere in the method (a `ref` local or field, a span or other ref struct built from it, `&`, `__makeref`, an inline array used as a span, or an `[UnscopedRef]` member), so writes through the alias are no longer read from a stale copy. Where the by-reference form would not compile (an async selection, or a `foreach` or `using` variable), the preview is now refused with an empty preview token and `guidanceMessage`. `extract_shared_expression_to_helper_preview` now refuses an occurrence that can run code or write while it reads a variable shared through such an alias or written by a closure, or a primary constructor parameter written anywhere in its type.
