---
category: Fixed
---

- **Fixed:** `extract_shared_expression_to_helper_preview` now refuses, with no preview token, an expression that writes, or may write, a local or parameter it would pass to the helper by value (`n++ + 10`, a `ref`/`out` argument, a property write on a type-parameter value). Previously the write was silently lost. The refusal also covers non-readonly calls on type-parameter or mutable-struct variables, even where nothing would be lost.
