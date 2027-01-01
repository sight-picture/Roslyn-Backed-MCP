---
category: Fixed
---

- **Fixed:** `set_project_property_preview` now writes the last declaration that has no condition on the element or its `PropertyGroup` (adding one if none exists) instead of the first `PropertyGroup`, and leaves conditional entries unchanged; `set_conditional_property_preview` updates the last declaration under the same condition. A value that only a later group already holds returns an empty `previewToken` with `guidanceMessage`, and the inherited-value warning no longer fires when the project file declares the property under a condition. "Set" replaces a self-appending value such as `$(DefineConstants);X` with the literal value.
