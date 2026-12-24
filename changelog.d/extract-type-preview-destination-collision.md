---
category: Fixed
---

- **Fixed:** `extract_type_preview` now returns an empty `previewToken` with `guidanceMessage` when the new type's file (the default or `newFilePath`) is inside the configured roots and already exists on disk or in the workspace; before, apply overwrote it. Choose another `newTypeName` or `newFilePath`. Closes `extract-type-preview-destination-collision`.
