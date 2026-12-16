---
category: Fixed
---
- **Fixed:** relocating a type keeps `extern alias` qualifiers in its namespace-scoped `using` directives instead of rewriting them to `global::` and refusing the preview, and qualifies array, tuple and type-argument alias targets written relative to the old namespace. Closes `relocated-declaration-import-preserve-extern-qualification`.
