---
category: Maintenance
---

- **Maintenance:** Quarantined the load-sensitive `WorkspaceForkApply_TestsDoNotBlockSourceWrite` test (flaked once in CI run 49298621528 and passed on re-run of the same SHA) until its wall-clock deadline is replaced by a readiness signal; tracked by `full-suite-load-sensitive-timeout-family`.
