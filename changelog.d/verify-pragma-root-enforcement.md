---
category: Fixed
---

- **Fixed:** `verify_pragma_suppresses` now applies the configured roots to `filePath`. A file outside the roots is not read; `reason` says so and `diagnosticFiresAtLineUnavailableReason` is `outside-configured-roots`. Migration: to keep such a file in use, move it under a configured root or add its directory to `ROSLYNMCP_SANCTIONED_ROOTS` (ADR 0053).
