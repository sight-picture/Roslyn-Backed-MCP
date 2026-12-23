---
category: Fixed
---

- **Fixed:** `extract_method_preview` now refuses a selection where a `ref` or `ref readonly` local, or an `in` / `ref readonly` parameter, would be passed into or returned from the new method by value, naming it in `guidanceMessage` with an empty preview token. Before, the preview compiled but lost writes made through the reference, or read a stale copy.
