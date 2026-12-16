---
category: Fixed
---

- **Fixed:** `scaffold_test_preview` now applies the configured roots to `referenceTestFile`, and it and `scaffold_first_test_file_preview` apply them to inferred sibling test files. A file outside the roots is not read, and `warnings` says so. Migration: to keep such a file in use, move it under a configured root or add its directory to `ROSLYNMCP_SANCTIONED_ROOTS` (ADR 0053).
