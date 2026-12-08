---
category: Fixed
---

- **Fixed:** Workspace load finalization reuses a single physical-path resolution per document when deciding in-project containment versus link refusal, avoiding inconsistent observations between the two checks. Closes `workspace-finalizer-double-physical-resolution`.