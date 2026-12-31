---
category: Fixed
---

- **Fixed:** `parameter_object_preview` refuses a method the compiler calls without an explicit call (an interpolated string handler, a range or list pattern, a query clause, among others), in any project or target framework that compiles the use. Before, the preview could bind the site to another overload without any error, or produce code that did not compile. Rewrite the site as an explicit call, then preview again. `suggest_refactorings` now gives manual parameter-object guidance for such a method, with `compile_check` as its only recommended tool.
