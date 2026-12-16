---
category: Fixed
---

- **Fixed:** `extract_interface_preview`, `split_service_with_di_preview`, `extract_interface_cross_project_preview`, `dependency_inversion_preview`, `extract_and_wire_interface_preview`, and `move_type_to_project_preview` now validate caller-supplied type names as C# identifiers before building destination paths and refuse destinations already occupied by a workspace document or on-disk file.
