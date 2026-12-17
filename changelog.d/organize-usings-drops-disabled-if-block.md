---
category: Fixed
---
- **Fixed:** `organize_usings_preview` and type-move unused-using cleanup now preserve `#if`-disabled import blocks when removing unused `using` directives; `move_type_to_project_preview` now refuses removing source files whose `Compile` item comes from an import or MSBuild property rather than deleting the file and leaving a broken item; isolated the disabled-registration test in `CompositeSplitServiceDiPreviewTests`. Closes `organize-usings-drops-disabled-if-block`, `move-type-linked-item-from-import-left-behind`, and `split-service-di-rewrites-disabled-registration`.
