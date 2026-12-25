---
category: Added
---

- **Added:** Optional `force` parameter (default `false`) on every tool that applies a solution preview token: the stable `rename_apply`, `organize_usings_apply`, `format_document_apply`, `code_fix_apply` and `apply_code_action`, the other `*_apply` token routes, `apply_with_verify` and `workspace_fork_apply`. `force: true` applies a preview whose diff was truncated; stale-token, path and conflict refusals still apply.
