---
category: Fixed
---

- **Fixed:** `change_signature_preview` supports `rename` and `reorder` on class, struct and record primary constructors, rewrites positional attribute applications (a reorder or remove could silently swap their values), and refuses a parameter rename that would change what existing code binds to or stop compiling.
