---
category: Fixed
---

- **Fixed:** `extract_method_preview` now refuses a selection that moves a `using` or `await using` declaration away from statements that follow it in the same block. Before, the preview disposed the resource when the new method returned. The refusal is an empty preview token with `guidanceMessage`; extend the selection to the end of the block or use a `using` statement.
