---
category: Fixed
---

- **Fixed:** `extract_method_preview` now refuses a `methodName` that is already taken, with an empty preview token and `guidanceMessage`: a method, property, field, event or primary constructor parameter visible in any declaration of the type (declared, inherited, of a containing type or imported by `using static`), an applicable extension method for an instance method, or a local, parameter or local function in scope where the new call goes. Before, the result compiled while existing calls, or the moved call itself, bound to the new method, or the new call bound to the local. This also refuses overload names that previously previewed without rebinding anything.
