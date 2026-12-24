---
category: Fixed
---
- **Fixed:** Interface-extraction previews (`extract_interface_preview`, `extract_interface_cross_project_preview`, `dependency_inversion_preview`, `extract_and_wire_interface_preview`) no longer refuse a valid result because an added project reference lacked its transitive references. `move_type_to_project_preview` now refuses a move whose result would not build because a needed project is hidden by `PrivateAssets`, asset filters or `DisableTransitiveProjectReferences`.
