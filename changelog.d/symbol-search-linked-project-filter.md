---
category: Fixed
---

- **Fixed:** `symbol_search` with `projectName` now returns only declarations of that project. A file linked into sibling projects no longer exposes a sibling's conditional declarations, and a declaration present in both projects reports the requested project. Filtered results now include that project's source-generated declarations, as unfiltered search already did.
