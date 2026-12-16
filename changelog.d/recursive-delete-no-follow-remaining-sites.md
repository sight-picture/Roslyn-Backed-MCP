---
category: Fixed
---

- **Fixed:** Test-result, coverage and fork-admission cleanup no longer uses a recursive delete that fails on a junction: the link is removed, its target is left untouched and the directory does not leak. A coverage directory that cannot be removed is now reported instead of silently ignored. Closes `recursive-delete-no-follow-remaining-sites`.
