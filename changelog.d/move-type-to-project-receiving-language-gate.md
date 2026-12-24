---
category: Fixed
---

- **Fixed:** `move_type_to_project_preview` now refuses, with guidance, a move whose declaration would be compiled out by `#if` in the selected destination head or in a head the source builds against, and reports compiler IDs for a `record` the destination language version cannot parse, instead of failing with a generic error or storing a preview that drops the type.
