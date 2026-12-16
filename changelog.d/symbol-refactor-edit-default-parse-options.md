---
category: Fixed
---

- **Fixed:** `split_service_with_di_preview` now honours the project's parse symbols when building the dropped-registration warning, and no longer attributes disabled code between members to the following member; it previously parsed the source with default options, so a registration inside an `#if`-enabled method was treated as disabled text and attributed to the next member (`symbol-refactor-edit-default-parse-options`).
