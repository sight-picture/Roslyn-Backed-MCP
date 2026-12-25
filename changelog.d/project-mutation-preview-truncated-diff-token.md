---
category: Fixed
---

- **Fixed:** some previews that cut their review now need `force: true` to apply; before, they applied without it. This covers (1) the Roslyn refactoring previews that return a solution diff, such as rename, organize usings, format, code fix, code action, extract, move and file creation, redeemed by `rename_apply`, `organize_usings_apply`, `format_document_apply`, `code_fix_apply`, `apply_code_action` (stable) and the other apply tools for those previews: refused when a file's diff is over 64 KiB, or over 16 KiB with no room left in the 64 KiB total; (2) `fix_all_preview` and `scaffold_test_batch_preview`: also refused when files are omitted from the review; (3) the project-file previews: `apply_project_mutation` (experimental) takes the same `force` flag. In these reviews a single file is now shown up to 64 KiB (was 16 KiB). `rename_preview` with `summary=true` shows no diff by request and also applies without `force`.
