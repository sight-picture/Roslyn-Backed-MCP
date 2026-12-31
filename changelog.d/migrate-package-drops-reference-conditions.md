---
category: Fixed
---

- **Fixed:** `migrate_package_preview` renames package references where they stand instead of collapsing them into one unconditional reference, so conditions, per-reference metadata and `Update`/`Remove` items survive the migration. It now refuses (`InvalidOperation`, "cannot be migrated safely") a project in which a `Remove` of the old package follows both a reference being renamed and an existing reference to the new package.
