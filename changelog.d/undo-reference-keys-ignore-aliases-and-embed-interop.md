---
category: Fixed
---

- **Fixed:** Solution-snapshot undo now treats project-reference alias and `EmbedInteropTypes` changes as unrestorable when `ReferenceKeys` differ, instead of ignoring metadata-only drift. Closes `undo-reference-keys-ignore-aliases-and-embed-interop`.