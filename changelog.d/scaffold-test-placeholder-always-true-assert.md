---
category: Fixed
---

- **Fixed:** Single and batch test scaffolds now mark unfinished static and constants-only tests as inconclusive in MSTest and NUnit or skipped in xUnit. Inaccessible targets retain their original explanation without an extra always-true assertion. Closes `scaffold-test-placeholder-always-true-assert`.
