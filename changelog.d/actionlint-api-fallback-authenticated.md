---
category: Fixed
---

- **Fixed:** `eng/verify-actionlint.ps1` now sends `GH_TOKEN`/`GITHUB_TOKEN` on the `api.github.com` asset fallback, and the dispatch/schedule `verify-release.ps1` CI step passes `github.token`, so the Network-category `VerifyActionlint_ReleaseUrlFailure_UsesPinnedApiAsset` test no longer fails on the shared 60/hour unauthenticated rate limit.
