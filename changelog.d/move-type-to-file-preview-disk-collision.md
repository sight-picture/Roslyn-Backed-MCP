---
category: Fixed
---

- **Fixed:** `move_type_to_file_preview` now returns an empty `previewToken` with `guidanceMessage` when the target file (the default or `targetFilePath`) is inside the configured roots and already exists on disk outside the loaded workspace; before, apply overwrote it. Choose another `targetFilePath`. Closes `move-type-to-file-preview-disk-collision`.
