---
category: Fixed
---

- **Fixed:** The experimental interface-extraction previews (`extract_interface_preview`, `extract_interface_cross_project_preview`, `dependency_inversion_preview`, `extract_and_wire_interface_preview`) now work on a generic class, or a class nested in one: the interface declares the enclosing type parameters its members use, with their constraints, and base lists, `replaceUsages` rewrites, constructor parameters and DI registrations pass the matching type arguments, where these previews refused with compiler errors before. `replaceUsages` now also rewrites constructed spellings such as `Repo<int>` and refuses the preview if the result would not compile, `dependency_inversion_preview` keeps the `?` of a nullable constructor parameter (also for a non-generic class), and a method's `where T : class` constraint keeps its nullable context in a receiving project that uses a different one.
