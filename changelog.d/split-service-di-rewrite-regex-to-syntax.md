---
category: Fixed
---

- **Fixed:** `split_service_with_di_preview` now rewrites `IServiceCollection` registrations across arbitrary receiver names, member-access expressions, fluent chains, explicit static calls, and direct `typeof(...)` registrations, and emits explicit warnings for `ServiceDescriptor`, keyed, `AddHostedService`, non-repeatable receiver, and `TryAdd` registrations (including `typeof`, `ServiceDescriptor`, keyed, and non-`services` receivers). Closes `split-service-di-rewrite-regex-to-syntax`.
