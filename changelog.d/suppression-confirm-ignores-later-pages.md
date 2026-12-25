---
category: Fixed
---

- **Fixed:** `verify_pragma_suppresses` no longer reports a suppressed diagnostic as "does not fire" when it sits past the first 200 diagnostics in the file. The confirmation compile check now reads every page of diagnostics, as `CompilationVerification` already does.
