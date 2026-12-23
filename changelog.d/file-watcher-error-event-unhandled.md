---
category: Fixed
---

- **Fixed:** A file watcher error (for example a buffer overflow) is no longer ignored. The affected workspaces report `isStale: true` with `staleReason: "external-edit"`, and a reload replaces the failed watchers before it reads disk. While the watchers cannot be restored, the workspace stays stale and each workspace call reloads it; on Linux raise `fs.inotify.max_user_watches` and `fs.inotify.max_user_instances`, or close unused workspaces. (`file-watcher-error-event-unhandled`)
