---
category: Fixed
---

- **Fixed:** `SymbolLocatorFactory` rejects mixed symbol-handle, metadata-name, and source-location parameters with `InvalidArgument` instead of silently picking a locator. Closes `symbol-locator-mixed-input-silently-accepted`.