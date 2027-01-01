---
category: Maintenance
---

- **Maintenance:** Seven workspace-retirement and restore-race test cases no longer spend their 30 s hang guard on the solution load that precedes the behavior under test, so a slow runner cannot fail them during setup. Closes `missing-root-retirement-provider-dispose-timeout-flake`.
