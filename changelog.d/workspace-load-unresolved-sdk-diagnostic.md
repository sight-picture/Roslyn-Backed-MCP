---
category: Added
---

- **Added:** When `workspace_load`, `workspace_reload` or a gated stale auto-reload fails because the workspace's global.json pins a .NET SDK the server cannot resolve, the `InternalError` envelope now carries an optional `unresolvedSdk` field (`requestedVersion`, `globalJson` relative to the loaded file's directory, `remediation`); `category`, `message` and `correlationId` are unchanged. Closes `workspace-load-unresolved-sdk-diagnostic`.
