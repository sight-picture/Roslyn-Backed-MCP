---
category: Fixed
---

- **Fixed:** `bulk_replace_type` no longer adds a redundant `using` (or an invalid `using <global namespace>;`) when the replaced type is a type argument in a base list and the type lives in the same namespace as the consumer. The global-namespace rewrite that was refused with CS1001 now previews cleanly.
