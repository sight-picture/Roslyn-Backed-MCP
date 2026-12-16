---
category: Fixed
---

- **Fixed:** `split_service_with_di_preview` now applies the configured roots to `hostRegistrationFile`. A file outside the roots is not read, the preview omits DI-registration changes, and `warnings` says so. Migration: to keep such a file in use, move it under a configured root or add its directory to `ROSLYNMCP_SANCTIONED_ROOTS` (ADR 0053).
