---
category: Maintenance
---

- **Maintenance:** CI runner parity contract tests now assert pinned `actions/setup-dotnet@` SHA shape and cross-job consistency instead of a single hard-coded commit, so Dependabot SHA bumps do not require test edits. Closes `ci-contract-test-pins-exact-action-sha`.