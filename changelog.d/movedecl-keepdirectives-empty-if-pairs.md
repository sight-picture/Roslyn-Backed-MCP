---
category: Fixed
---

- **Fixed:** Moving a top-level type no longer leaves an `#if`/`#endif` pair around nothing in the retained source file. A pair that still encloses any text is kept. Closes `movedecl-keepdirectives-empty-if-pairs`.
