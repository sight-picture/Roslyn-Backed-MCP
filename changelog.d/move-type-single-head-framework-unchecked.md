---
category: Fixed
---

- **Fixed:** `move_type_to_project_preview`, `extract_interface_cross_project_preview`, `dependency_inversion_preview`, and `extract_and_wire_interface_preview` now enforce target-framework compatibility for single-targeted destinations and dependencies and select the compatible compilation head of multi-targeted interface projects for source, consumer, and linked-document references. Closes `move-type-single-head-framework-unchecked` and `interface-routes-multi-target-reference-single-head`.
