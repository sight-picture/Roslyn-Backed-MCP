---
category: Fixed
---

- **Fixed:** `move_type_to_project_preview` adds project references for the types the moved declaration uses, covers every linked copy and target framework of the source and destination files, and compiles the pending solution. A move that would introduce compiler errors is refused with the project, file names and diagnostic IDs.
