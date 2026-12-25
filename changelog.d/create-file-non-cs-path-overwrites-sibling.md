---
category: Fixed
---

- **Fixed:** A new file whose destination does not end in the project's source extension no longer overwrites the sibling source file (`Cat.txt` or `Cat.csx` replaced `Cat.cs`, unpreviewed and not restored by undo) or leaves a stray copy. `create_file_preview`, `move_file_preview`, `move_type_to_file_preview`, `extract_type_preview` and `change_type_namespace_preview` now refuse such a destination with an empty `previewToken` and a `guidanceMessage`. Apply routes, including `apply_code_action` and `code_fix_apply`, return `success:false` for any added document that would be written to another path, and a destination on another network share is now written where it was previewed. Closes `create-file-non-cs-path-overwrites-sibling`.
