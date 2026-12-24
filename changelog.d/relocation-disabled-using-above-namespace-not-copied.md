---
category: Fixed
---

- **Fixed:** `extract_type_preview`, `move_type_to_project_preview`, `change_type_namespace_preview`, `split_class_preview` and `split_service_with_di_preview` now keep `#if`-guarded `using` directives in the files they generate, including disabled blocks above the namespace, and no longer move the namespace line inside a guard or leave an unmatched `#endif`.
