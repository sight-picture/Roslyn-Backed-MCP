---
category: Fixed
---

- **Fixed:** A failed `apply_composite` no longer replaces the previous undo target when it wrote nothing: `revert_last_apply` now reverts the previous apply. After a partial edit or delete failure it restores only the files the composite wrote, so a file it never reached keeps any later edit. Closes `composite-failed-apply-displaces-undo-target`.
