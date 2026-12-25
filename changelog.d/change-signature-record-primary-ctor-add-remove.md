---
category: Fixed
---

- **Fixed:** `change_signature_preview` now refuses an add, remove or reorder that compiles cleanly but changes what existing code means: a reference spelled like a removed or added parameter would bind to a different symbol (for example a field), or a deconstruction, positional pattern or `var (a, b)` pattern would use a different `Deconstruct` method or parameter order. Before, the preview succeeded and applying it silently changed behavior. Part of `change-signature-record-primary-ctor-add-remove`.
