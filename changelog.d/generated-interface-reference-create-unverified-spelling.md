---
category: Fixed
---

- **Fixed:** `extract_interface_preview`, `extract_interface_cross_project_preview`, `dependency_inversion_preview` and `extract_and_wire_interface_preview` no longer write a reference to the generated interface that was never checked. When no spelling binds to it at a use site (an extern alias hides it, or another type has the same full name), the preview is refused with the file, line and "cannot be re-pinned".
