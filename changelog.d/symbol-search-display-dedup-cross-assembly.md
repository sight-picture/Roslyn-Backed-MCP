---
category: Fixed
---

- **Fixed:** `symbol_search` no longer drops a result because another source assembly declares a symbol with the same display string. An unfiltered search now returns a linked-file symbol once per declaring assembly; with `summary=true` those entries carry no `project` and look identical. Closes `symbol-search-display-dedup-cross-assembly`.
