---
category: Fixed
---

- **Fixed:** Analyzer shadow dependency resolution now surfaces `IOException` from shadow-copy/load instead of treating it as a missing dependency. Closes `analyzer-shadow-resolve-swallows-io`.