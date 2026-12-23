---
category: Fixed
---

- **Fixed:** `extract_method_preview` now compiles its result first and refuses one that adds a compiler error or a nullable warning (CS86xx/CS87xx), naming each diagnostic in `guidanceMessage` with an empty preview token. Before, extracting code that relied on a null guard left in the caller (for example on a field), or a selection whose types or names did not resolve in the new method, returned an appliable preview. A method extracted from a `readonly` struct member is now emitted `readonly`.
