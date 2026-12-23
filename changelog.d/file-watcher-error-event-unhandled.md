---
category: Fixed
---

- **Fixed:** A file watcher error is no longer ignored. After a buffer overflow (for example heavy build or copy activity) the server compares the watched files with their content at the last load and reports `isStale: true`, `staleReason: "external-edit"` only if one was added, removed or changed. Any other watcher error marks the affected workspaces stale until a reload replaces the watchers; while they cannot be restored each workspace call reloads, and on Linux raise `fs.inotify.max_user_watches` and `fs.inotify.max_user_instances` or close unused workspaces. (`file-watcher-error-event-unhandled`)
