---
category: Fixed
---

- **Fixed:** Apply routes (`apply_code_action`, `apply_text_edit`, `apply_multi_file_edit`, `apply_composite`, `rename_apply`, `organize_usings_apply`, `format_document_apply`, `format_range_apply`, `code_fix_apply`, and sibling `*_apply` / pragma-suppression / fork-apply tools) now refuse before any write when a target workspace source file has no byte-order mark and is not valid UTF-8 (for example, BOM-less Latin-1), returning `Success: false` in the existing response DTO instead of overwriting non-ASCII bytes with `U+FFFD`. `DocumentSetPersistenceService` also preserves existing BOM-carrying encodings on write.
