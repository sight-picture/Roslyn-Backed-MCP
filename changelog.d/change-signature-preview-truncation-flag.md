---
category: Fixed
---

- **Fixed:** `preview_multi_file_edit`, `extract_shared_expression_to_helper_preview`, `change_signature_preview` (add, remove and reorder), `restructure_preview`, `replace_string_literals_preview` and `parameter_object_preview` (all experimental) now need `force: true` to apply when their review cuts a file's diff; before, they applied without it. A file's diff is cut when it is over 64 KiB, or over 16 KiB with no room left in the 64 KiB total. A single file is now shown up to 64 KiB (was 16 KiB), and no file is omitted from these reviews.
