---
category: Fixed
---
- **Fixed:** `change_type_namespace_preview` now refuses a destination namespace that is not a dot-separated list of C# identifiers, instead of truncating it, emitting uncompilable code, or writing the extra text into the new file. Escaped spellings are normalized. Closes `relocation-destination-namespace-syntax-validation`.
