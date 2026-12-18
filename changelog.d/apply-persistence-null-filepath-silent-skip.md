---
category: Fixed
---

- **Fixed:** Stable `*_apply` routes (`apply_code_action` and siblings) and `workspace_fork_apply` now refuse reviewed added, changed, and removed documents with a `null` or whitespace `FilePath` before disk or fork mutation (`ApplyResultDto` `success: false` on stable apply; `InvalidOperation` before fork creation on `workspace_fork_apply`), instead of silently skipping them. Closes `apply-persistence-null-filepath-silent-skip`.
