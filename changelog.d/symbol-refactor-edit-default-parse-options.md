---
category: Fixed
---

- **Fixed:** `split_service_with_di_preview` now attributes a dropped-registration warning to the partition that owns the statement, and counts only live statements; it previously parsed the source with default options, so a registration inside an `#if`-enabled method was attributed to the next member and counted from disabled text (`symbol-refactor-edit-default-parse-options`).
