---
category: Fixed
---

- **Fixed:** `move_type_to_project_preview` now refuses when an inaccessible source dependency would silently rebind to an unrelated same-named destination type, while continuing to allow compatible internal destination polyfills. Both `move_type_to_project_preview` and `change_type_namespace_preview` now refuse moving an arity-zero type when the receiver assembly already declares a namespace with the same name (`CS0101`), while preserving arity-one generic controls. Closes `move-type-internal-dependency-rebinding` and `moved-type-receiver-namespace-name-conflict`.
