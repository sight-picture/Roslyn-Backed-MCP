---
category: Fixed
---

- **Fixed:** `split_service_with_di_preview` now rewrites or warns about registrations in the source file when `hostRegistrationFile` names another file, holds no registration, or is outside the configured roots, and warns about `services.Add*` registrations and generic `services.TryAdd*<...>()` statements in other files (split-service-di-host-differs-source-registrations-lost).
