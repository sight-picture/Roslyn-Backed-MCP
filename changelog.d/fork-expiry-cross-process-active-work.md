---
category: Fixed
---

- **Fixed:** expiry sweep and fork cleanup no longer delete a retained fork that another server process is loading, building, testing or fork-applying from; hosts coordinate through two hold files inside the fork, so on Windows the outermost fork, and every directory above it, cannot be renamed while an admission or fork-apply from it runs, and hosts from earlier releases can still delete a fork a newer host is using. See [ADR 0060](https://github.com/sight-picture/Roslyn-Backed-MCP/blob/main/docs/decisions/0060-fork-ownership-across-processes.md) (`fork-expiry-cross-process-active-work`).
