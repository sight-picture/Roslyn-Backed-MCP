---
category: Added
---

- **Added:** `extract_type_preview` accepts a qualified `typeName` (`Ns.Outer.Foo`, ``Foo`1``, `global::Foo`) to choose one declaration; a qualified name that still matches several types returns an empty `previewToken` with a `guidanceMessage`.
