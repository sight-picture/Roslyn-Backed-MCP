---
category: Fixed
---

- **Fixed:** `parameter_object_preview`, `restructure_preview` and `replace_string_literals_preview` handle a file that several project documents own (linked files, multi-targeting). Each physical file gets one diff and every owner gets the same text. A preview is now refused when the owners would be rewritten differently. `parameter_object_preview` also refuses when such a rewrite adds compiler errors in an owning project, or when another project already maps the new record's path. (`parameter-object-physical-diff-reconciliation`)
