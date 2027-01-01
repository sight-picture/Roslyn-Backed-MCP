---
category: Fixed
---

- **Fixed:** `split_service_with_di_preview` forwarding stubs now keep generic type arguments, constraint clauses and `ref` returns, and cast by-value `dynamic` arguments so the call cannot rebind at run time. Static or `__arglist` non-private listed methods, and abstract or explicit-interface listed methods, are refused with a specific reason. (`split-service-refuse-unsupported-method-signatures`)
