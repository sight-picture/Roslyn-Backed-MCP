---
category: Fixed
---

- **Fixed:** Closing a workspace while a request was still working on it no longer leaves entries behind in the dependency-injection scan, MSBuild evaluation, compilation, rename-hint, build/test command-gate or workspace-lock caches. MSBuild evaluation now keeps only the evaluated properties and items and releases the `ProjectCollection` immediately, so a reload or close during an evaluation cannot leave it undisposed. (`per-workspace-caches-publish-after-close`)
