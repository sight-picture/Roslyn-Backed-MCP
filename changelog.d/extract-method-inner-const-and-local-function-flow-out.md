---
category: Fixed
---

- **Fixed:** `extract_method_preview` now leaves a selected `const` declaration or local function in the caller, after the new call, when only code outside the selection uses it. It refuses with an empty preview token and `guidanceMessage` when a declaration is needed both by the moved code and outside it, or when nothing but such declarations is selected. Before, a local function used after the selection left a result that did not compile (`CS0103`), and a `const` came back as a `var` local, which broke later uses that need a constant.
