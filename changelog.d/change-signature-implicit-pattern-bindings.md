---
category: Fixed
---

- **Fixed:** `change_signature_preview` now refuses an edit that changes where the compiler calls the edited member without an explicit call (`foreach`, `await`, disposal, patterns, deconstruction, collection initializers and expressions, queries, interpolated string handlers, spread elements, operators and implicit constructor calls), or that moves a surviving parameter while such a use or a method group exists. Previously these previews were accepted and could change behaviour without any compiler error. Rewrite the reported site as an explicit call, then retry.
