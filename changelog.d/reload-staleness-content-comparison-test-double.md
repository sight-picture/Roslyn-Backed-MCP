---
category: Maintenance
---

- **Maintenance:** The test suite's file-watcher fakes share one pass-through double (`DelegatingFileWatcher`), so a change to the watcher's capture and clear members touches one test file instead of five. Test-only; prerequisite for `reload-staleness-content-comparison`.
