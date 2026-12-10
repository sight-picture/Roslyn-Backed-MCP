---
category: Fixed
---

- **Fixed:** `apply_composite` now writes to the link-resolved path that passed root validation, so a link changed between validation and write cannot redirect it; for a file reached through a symbolic link or junction, `appliedFiles` names the resolved target. Closes `composite-revalidation-canonical-path-toctou`.
