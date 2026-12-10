---
category: Added
---

- **Added:** When `workspace_load`, `workspace_reload` or a gated stale auto-reload fails because the workspace's global.json pins a .NET SDK the server cannot resolve, the `InternalError` envelope can now carry an optional `unresolvedSdk` field (`requestedVersion`, `globalJson` relative to the loaded file's directory, `remediation`). The field is present only when the server can validate the resolver's report and the pinning global.json is in the loaded file's directory, an ancestor or a descendant; `category`, `message` and `correlationId` are unchanged. Closes `workspace-load-unresolved-sdk-diagnostic`.
