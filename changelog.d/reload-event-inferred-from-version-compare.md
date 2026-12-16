---
category: Fixed
---

- **Fixed:** After a failed workspace reload, the reload event now follows whether that reload replaced the workspace, not whether the version number changed. This closes a latent race reachable through the workspace manager API. Closes `reload-event-inferred-from-version-compare`.
