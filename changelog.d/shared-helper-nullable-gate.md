---
category: Fixed
---

- **Fixed:** `extract_shared_expression_to_helper_preview` now refuses a rewrite that would add a nullable warning, not only a compiler error. This happens when a matched expression relies on a null check at its original site that the helper body or the helper call cannot see, for example `h.Name` used after `if (h.Name != null)` (CS8603, CS8604) or `h.Count.Value` after `HasValue` (CS8629).
