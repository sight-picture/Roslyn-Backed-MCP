---
category: Fixed
---

- **Fixed:** `parameter_object_preview`, `split_service_with_di_preview` and `symbol_refactor_preview` now say why they refuse an unsupported request or code shape instead of returning a generic error, without publishing directory paths or copied source. `symbol_refactor_preview` also keeps the reason when one of its operations refuses. Closes `experimental-preview-shape-refusals-swallowed`.
