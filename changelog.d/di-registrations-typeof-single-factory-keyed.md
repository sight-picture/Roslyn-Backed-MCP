---
category: Fixed
---

- **Fixed:** `get_di_registrations` now reports service and implementation types for single-`typeof`, `typeof` + factory/instance, and keyed registrations (no more `unknown`, or the key's type as the implementation), includes `TryAddKeyed*` in override chains, and groups override chains by service type and key so different keys no longer override each other (`di-registrations-typeof-single-factory-keyed`).
