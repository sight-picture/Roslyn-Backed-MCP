---
category: Fixed
---

- **Fixed:** a preview whose review cannot show every write is now refused at apply unless `force: true` is passed. `rename_apply`, `organize_usings_apply`, `format_document_apply`, `code_fix_apply`, `apply_code_action` (stable) and the other preview-token apply tools now refuse by default when any file's diff cannot be shown in full: over 64 KiB, or over 16 KiB with no room left in the 64 KiB total. Some of these previews applied silently before. A single file's review can now be up to 64 KiB (was 16 KiB). `apply_project_mutation` (experimental) takes the same `force` flag and refuses a cut project-file preview the same way.
