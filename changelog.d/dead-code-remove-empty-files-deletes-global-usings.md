---
category: Fixed
---

- **Fixed:** `remove_dead_code_preview` with `removeEmptyFiles`, `move_type_to_project_preview` and `change_type_namespace_preview` now keep a file that declares a `global using` directive instead of deleting it with the directive; a relocated file no longer repeats it (`dead-code-remove-empty-files-deletes-global-usings`).
