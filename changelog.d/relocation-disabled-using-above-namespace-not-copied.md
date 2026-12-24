---
category: Fixed
---

- **Fixed:** `extract_type_preview`, `move_type_to_project_preview`, `change_type_namespace_preview`, `split_class_preview` and `split_service_with_di_preview` now keep an `#if` block of `using` directives that closes before the next declaration, including a disabled block above the namespace, in the files they generate, and carry the file's `#define`/`#undef` lines with any guard. A block that also encloses other code is not covered by this fix.
