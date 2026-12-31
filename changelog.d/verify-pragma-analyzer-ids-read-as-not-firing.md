---
category: Fixed
---

- **Fixed:** `verify_pragma_suppresses` now asks the loaded analyzers about non-compiler ids, so `diagnosticFiresAtLine` is `true` for a firing analyzer diagnostic instead of `false`. An id that no loaded analyzer of the owning project lists (including a source generator's diagnostic id that does not fire at the line) now reads `null` with `confirmation-failed` instead of `false`.
