---
category: Fixed
---

- **Fixed:** `split_service_with_di_preview` forwarding stubs now pass `ref`, `out`, `in` and `ref readonly` arguments with their modifiers, so an `in` overload is no longer silently rebound to a by-value one. (`split-service-forward-ref-out-in-arguments`)
