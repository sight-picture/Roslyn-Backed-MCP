---
category: Fixed
---

- **Fixed:** `change_type_namespace_preview` now refuses a `newFilePath` that already holds a file on disk or a workspace document, so apply can no longer overwrite it, and the refusal explains how to recover. Closes `change-namespace-relocation-disk-collision-and-public-refusal`.
