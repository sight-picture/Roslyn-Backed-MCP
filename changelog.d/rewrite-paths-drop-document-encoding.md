---
category: Fixed
---

- **Fixed:** `restructure_preview`, `replace_string_literals_preview`, `parameter_object_preview` and `symbol_refactor_preview`'s restructure operation keep a rewritten file's encoding and byte-order mark. Applying them used to turn a UTF-16 file, or a UTF-8 file with a BOM, into UTF-8 without one. (`rewrite-paths-drop-document-encoding`)
