---
category: Fixed
---

- **Fixed:** The refusal to apply a truncated preview advised `force: true`, but no apply tool accepted it. The token apply tools, `apply_with_verify` and `workspace_fork_apply` now accept the option, and the `workspace_fork_apply` refusal names it. Closes `apply-refusal-advises-unaccepted-force`.
