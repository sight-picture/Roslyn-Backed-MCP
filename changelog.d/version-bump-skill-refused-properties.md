---
category: Added
---

- **Added:** `set_project_property_preview` and `set_conditional_property_preview` accept `Version` and `VersionPrefix`, previously refused with `InvalidOperation` "is not supported"; that refusal message and both `propertyName` parameter descriptions now list the two names. The `version-bump` skill now passes `value`, finds the declaring file before editing, previews and applies one file at a time and reverts with `revert_apply_by_sequence`.
