---
category: Fixed
---

- **Fixed:** `find_consumers` now classifies types named in generic DI registration calls (`Add*`, `AddKeyed*`, `TryAdd*`, `TryAddKeyed*`, `AddHostedService`) as `DIRegistration` instead of `GenericArgument`.
