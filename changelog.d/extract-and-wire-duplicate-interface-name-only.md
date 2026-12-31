---
category: Fixed
---

- **Fixed:** `extract_and_wire_interface_preview` no longer refuses when the type implements a same-named interface of a different arity, such as `IFoo<int>` while extracting `IFoo`.
