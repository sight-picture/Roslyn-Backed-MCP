---
category: Fixed
---

- **Fixed:** `extract_and_wire_interface_preview` no longer refuses when the type implements a same-named interface of a different arity, such as `IFoo<int>` while extracting `IFoo`. The duplicate-interface refusal now reaches the caller with its corrective message instead of the generic invalid-operation text (experimental tool; same error category).
