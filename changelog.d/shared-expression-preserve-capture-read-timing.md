---
category: Fixed
---

- **Fixed:** `extract_shared_expression_to_helper_preview` now refuses an expression whose by-value helper parameter could differ from the captured variable: a shared variable read by an expression that can run code, or a variable captured by a lambda or query inside the expression and written anywhere in the member. A struct whose fixed-size buffer is used as a pointer anywhere in the member counts as shared. Closes `shared-expression-preserve-capture-read-timing`.
