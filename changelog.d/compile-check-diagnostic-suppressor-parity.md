---
category: Fixed
---

- **Fixed:** `compile_check`, `project_diagnostics` and `diagnostic_details` now honor a project's registered `DiagnosticSuppressor`s, so a diagnostic that the real build suppresses is no longer reported. `verify_pragma_suppresses`, `validate_workspace` and `validate_recent_git_changes` read the same results and change accordingly.
