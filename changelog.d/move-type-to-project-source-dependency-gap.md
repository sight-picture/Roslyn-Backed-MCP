---
category: Fixed
---

- **Fixed:** `move_type_to_project_preview` no longer offers a move whose result does not compile because the moved type uses a type left in the source project. It adds the project reference the destination needs, or refuses with the reason (a circular dependency, or a different type of the same name in the destination).
