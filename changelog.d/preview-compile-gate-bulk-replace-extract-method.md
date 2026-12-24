---
category: Fixed
---

- **Fixed:** `bulk_replace_type_preview` and `replace_invocation_preview` now return an empty `previewToken` with `guidanceMessage` when the rewrite would add compiler errors (for example a replacement interface that lacks a member consumers call), and `extract_method_preview` does the same for a selection that starts inside a statement instead of silently leaving that statement behind.
