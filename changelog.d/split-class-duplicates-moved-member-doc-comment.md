---
category: Fixed
---

- **Fixed:** a removed member's documentation no longer stays behind. `move_type_to_file_preview`, `remove_dead_code_preview` and `remove_interface_member_preview` left the removed declaration's `///` comment in the source file, where it documented the next member or was duplicated in the new file. `split_class_preview` copied a moved member's comments into both files; documentation, and comments after the last `#region`/`#if` directive or trailing the member, now move with it, while earlier ones stay with the original. A header comment on a file's first type, in a file with no usings or namespace, is still copied into the new file as before. Response shapes are unchanged.
