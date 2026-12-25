---
category: Fixed
---

- **Fixed:** `extract_shared_expression_to_helper_preview` now refuses an expression whose by-value helper parameter could differ from the captured variable: a shared variable read by an expression that can run code, or a variable captured by a lambda or query inside the expression and written anywhere in the member; `extract_method_preview` now passes a struct by `ref` when its fixed-size buffer is used as a pointer, and returns an empty `previewToken` with `guidanceMessage` when that `ref` would not compile (for example the pointer is taken inside the selection and the struct cannot be passed by reference). Closes `shared-expression-preserve-capture-read-timing`.
