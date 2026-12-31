---
category: Fixed
---

- **Fixed:** `split_class_preview` keeps the `#if` guards around the split type and around the moved members on the new partial file, and no longer leaves half of a directive chain in either file. Attributes and documentation that a conditional block ahead of a moved member holds for another configuration now move with it; a block that mixes them with other code returns an empty `previewToken` with `guidanceMessage`.
