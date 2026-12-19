---
category: Maintenance
---

- **Maintenance:** `WorkspaceForkApply_TestsDoNotBlockSourceWrite` and the fork-fault drain test now wait on the blocking runner's readiness signal (or the fork's own failure) instead of a 45 s wall-clock deadline that flaked on loaded Windows shards (CI run 49298621528); the 2 s source-write deadline is gone and only a 5 min liveness backstop remains. Part of `full-suite-load-sensitive-timeout-family`.
