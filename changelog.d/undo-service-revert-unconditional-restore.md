---
category: Fixed
---

- **Fixed:** `revert_last_apply` and `revert_apply_by_sequence` no longer overwrite or delete an edit made after the apply. When a file they would restore holds neither its pre-apply content nor what the apply left (edited, replaced, deleted or unreadable), they return `reverted: false`, name the file in `message`, restore nothing and keep the undo entry. Put the applied content back and retry, or revert by hand. See ADR 0057. Closes `undo-service-revert-unconditional-restore`.
