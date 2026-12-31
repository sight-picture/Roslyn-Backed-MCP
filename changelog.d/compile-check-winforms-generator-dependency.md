---
category: Fixed
---

- **Fixed:** `compile_check` and the other analyzer-running tools no longer report false `CS8784` generator failures (and the `CS0103` errors that follow) when an analyzer depends on an analyzer assembly in another directory of the same project, as the Windows Forms analyzer pack does. Windows-only defect: the shadow-copy loader now resolves those sibling dependencies.
