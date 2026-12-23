---
category: Fixed
---

- **Fixed:** `extract_method_preview` now passes a `ref` or `out` parameter of the enclosing method to the new method by reference. Before, it was copied by value, so the extracted code could read a stale value or lose a write. Because the reference is now preserved, the preview can refuse, with an empty preview token and `guidanceMessage`, a selection it accepted before when the result would not compile or would add a nullable warning: for example a `ref` ref-struct parameter combined with a `stackalloc` local, a ref-struct result assigned to an existing local, or a non-nullable `ref` parameter that may be null where the selection starts (`CS8601`). It also refuses a selection that ref-assigns such a parameter (`p = ref x;`).
