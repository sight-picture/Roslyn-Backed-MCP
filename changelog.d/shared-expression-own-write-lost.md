---
category: Fixed
---

- **Fixed:** `extract_shared_expression_to_helper_preview` now refuses, with no preview token, an expression that writes, or may write, a local or parameter it would pass to the helper by value (`n++ + 10`, a `ref`/`out` argument, a property write on a type-parameter value); the refusal also covers non-readonly calls, `ToString()` included, on type-parameter, tuple or mutable-struct variables (nullable ones included), even where nothing would be lost. `extract_method_preview` now passes a variable by reference when the selection writes through it in a way data flow does not report (a property, indexer or event write on a type-parameter value, a write through `?.`, `!` or `checked`, a struct event subscription) and the caller uses it again, and where the variable cannot be passed by reference it returns no token and says why. Previously both tools silently lost such writes.
