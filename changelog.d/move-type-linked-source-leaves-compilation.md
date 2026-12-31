---
category: Fixed
---

- **Fixed:** `move_type_to_file_preview`, `extract_type_preview`, `extract_interface_preview`, `change_type_namespace_preview`, `split_class_preview` and `split_service_with_di_preview` now refuse (empty `previewToken` with `guidanceMessage`) when a project that compiles the source file would not compile the new file, for example a linked source file whose sibling path no `Compile` item of that project matches, or an excluded folder; such previews previously succeeded and applying them dropped the moved code from that build. Closes `move-type-linked-source-leaves-compilation`.
