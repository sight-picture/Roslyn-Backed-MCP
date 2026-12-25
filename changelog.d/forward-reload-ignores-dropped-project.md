---
category: Fixed
---

- **Fixed:** An apply no longer treats a workspace reload that dropped a project as synchronized. `apply_composite` and `apply_project_mutation` now return `success: false` with the written files and a recovery instruction, and a failed refactoring apply that the workspace had accepted, and whose rollback reload drops a project, now records a reload recovery as the `revert_last_apply` target. (`forward-reload-ignores-dropped-project`)
