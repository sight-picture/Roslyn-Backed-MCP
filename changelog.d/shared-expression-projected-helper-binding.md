---
category: Fixed
---

- **Fixed:** `extract_shared_expression_to_helper_preview` now refuses when the generated helper body would bind differently from the selected expression (another overload, a lost constant, a different checked context or a local function), and when the helper name already names a member visible in the type, which could rebind existing calls to the helper.
