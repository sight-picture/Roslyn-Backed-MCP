---
category: Fixed
---

- **Fixed:** The actionlint download's GitHub API fallback now authenticates with `GH_TOKEN`/`GITHUB_TOKEN` when set, so hosted runs no longer hit the anonymous rate limit. The token is not forwarded on redirects.
