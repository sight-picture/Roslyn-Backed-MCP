---
category: Fixed
---

- **Fixed:** `migrate_package_preview` no longer keeps the replaced package's version on the new reference. `VersionOverride` is rewritten to `newVersion` under central package management and dropped without it, and a `<Version>` child element is removed.
