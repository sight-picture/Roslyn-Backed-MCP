---
category: Added
---

- **Added:** `upload-coverage-csharp` job in `.github/workflows/ci.yml` uploads the existing dispatch/schedule Cobertura coverage report to GitHub's code coverage API via `actions/upload-code-coverage`, in addition to the existing 30-day `code-coverage` artifact. PR/merge-queue coverage collection stays disabled per the documented CI_POLICY.md decision (sharded coverage-merge semantics are not yet implemented).
