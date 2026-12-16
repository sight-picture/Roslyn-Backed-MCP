---
category: Fixed
---
- **Fixed:** relocating or moving a type now emits the `extern alias` directives the moved declaration uses. `move_type_to_project_preview` rewrites the alias to `global::` when the destination project reaches the same symbols that way, and refuses when it cannot. Closes `moved-declaration-preserve-extern-aliases`.
