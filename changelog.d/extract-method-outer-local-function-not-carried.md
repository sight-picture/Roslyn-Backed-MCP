---
category: Fixed
---

- **Fixed:** `extract_method_preview` now refuses a selection that uses a local function, local constant or other local declared in the method outside the selection, naming it in `guidanceMessage` with an empty preview token. Before, the preview either did not compile or, when a field had the same name as a local constant, compiled and read the field instead.
