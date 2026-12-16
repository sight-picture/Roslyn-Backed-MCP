---
category: Fixed
---

- **Fixed:** `split_service_with_di_preview` and `split_class_preview` (experimental) now refuse a new-file destination outside the configured roots before checking the filesystem. Migration: choose a destination under a configured root (ADR 0053).
