---
category: Fixed
---

- **Fixed:** `split_class_preview` and `split_service_with_di_preview` now copy `extern alias` directives, file-level and namespace-level, into the files they create, so moved members that use an alias compile. (`split-previews-drop-extern-alias-directives`)
