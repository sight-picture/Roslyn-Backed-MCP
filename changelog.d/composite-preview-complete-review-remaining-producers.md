---
category: Fixed
---

- **Fixed:** `split_class_preview`, `migrate_package_preview` and `split_service_with_di_preview` now refuse, without issuing a token, when the diff is too large to show every write (new files show as added from `/dev/null`); project-file previews, including the stable package, project-reference, property and target-framework ones, keep a file's dominant line ending instead of rewriting a CRLF file as LF.
