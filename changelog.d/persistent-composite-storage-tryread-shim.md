---
category: Maintenance
---

- **Maintenance:** Documented that `PersistentCompositeStorage.TryPeek` is the non-consuming disk read path after removing the `TryRead` compat shim; tests use `TryPeek`/`TryClaim` only. Closes `persistent-composite-storage-tryread-shim`.