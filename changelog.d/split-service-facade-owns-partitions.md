---
category: Changed
---

- **Changed:** `split_service_with_di_preview` (experimental) now keeps the source constructor's signature and has the facade create the partitions, so direct `new` callers and DI registrations are unchanged and a transient dependency stays one instance; it no longer edits registrations or emits DI warnings. Migration: drop the removed `hostRegistrationFile` argument and do not add partition registrations by hand. See ADR 0058.
