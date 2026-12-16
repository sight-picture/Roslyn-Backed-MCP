---
category: Fixed
---

- **Fixed:** `extract_method_preview` now emits an `async Task` or `async Task<T>` method with an `await` call site when the selected statements contain `await` (or returns an in-DTO `GuidanceMessage` refusal when an async extracted method would return a `ref struct`), preserves mutations to outer struct locals passed in and read afterwards, and inserts the extracted method into the selection's own immediate enclosing type when multiple same-named or nested types exist in one file. Closes `extract-method-await-yields-non-async`, `extract-method-struct-local-write-lost`, and `extract-method-inserts-into-wrong-same-named-type`.
