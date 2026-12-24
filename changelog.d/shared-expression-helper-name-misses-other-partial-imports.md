---
category: Fixed
---

- **Fixed:** `extract_shared_expression_to_helper_preview` now checks the helper name against every declaration of a partial type, not only the example's. For an `internal` or `public` helper it also refuses a name that a derived type, or a file importing the type with `using static`, already uses for something else. Before, those calls silently bound to the new helper.
