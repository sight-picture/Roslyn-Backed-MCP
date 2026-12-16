---
category: Fixed
---

- **Fixed:** `split_service_with_di_preview` now adds partition registrations for every matching `services.Add*<...>()` statement in every workspace file, each with its own lifetime, and keeps the original statement unchanged (interface mappings and factories are no longer replaced). Comments, strings, `#if`-disabled code and same-named types are left alone; `warnings` names each detected registration that was not rewritten; `TryAdd*` calls using `typeof` or a receiver other than `services` are not detected (split-service-di-rewrite-first-registration-only).
