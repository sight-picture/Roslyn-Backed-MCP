---
category: Fixed
---

- **Fixed:** `extract_method_preview` now refuses a selection that uses a method, lambda or local-function parameter, or a method type parameter, that the new method would not receive (for example a parameter the selection only writes), naming it in `guidanceMessage` with an empty preview token. Before, when a field, property or nested type had the same name, the preview compiled and silently wrote or read that member instead.
