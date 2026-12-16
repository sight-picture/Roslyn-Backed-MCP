---
category: Fixed
---

- **Fixed:** `move_type_to_project_preview` refuses a namespace change that would leave a consumer unable to find the moved type, and names the affected files. Preview with `preserveNamespace=true` and omit `targetNamespace` to keep consumers compiling.
