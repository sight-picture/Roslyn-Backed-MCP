---
category: Fixed
---

- **Fixed:** Moving a top-level type no longer leaves empty `#if`/`#endif` pairs in the retained source file when conditional text travels with the moved declaration. Closes `movedecl-keepdirectives-empty-if-pairs`.