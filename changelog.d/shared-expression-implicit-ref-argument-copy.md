---
category: Fixed
---

- **Fixed:** `extract_shared_expression_to_helper_preview` now refuses a variable occurrence in a position not known to copy it, such as an implicit `in` or `ref readonly` argument, an `in` operator operand or user-defined conversion, a value-type member receiver, an element receiver, an interpolation hole or a condition; a value-returning helper would hand the caller a copy. Closes `shared-expression-implicit-ref-argument-copy`.
