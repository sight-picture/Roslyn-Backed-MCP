---
category: Fixed
---

- **Fixed:** `prompts/get` with an unknown, closed or evicted `workspaceId` now returns `-32602` with the `WorkspaceNotFound` or `WorkspaceEvicted` category and remediation that `tools/call` returns, instead of `-32603` "unexpected internal error" (`prompts-get-unknown-workspace-internal-error`).
