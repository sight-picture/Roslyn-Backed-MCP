---
category: Fixed
---

`find_type_mutations` now reports private methods that directly write instance state, including coalescing assignments, and excludes writes to local or unrelated collections.
