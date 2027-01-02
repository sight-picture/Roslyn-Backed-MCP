---
category: Fixed
---

- **Fixed:** `extract_type_preview` no longer previews an extraction from whichever declaration comes first when `typeName` matches several types in the file (nested namesakes, `Foo` and `Foo<T>`, the same name in two namespaces). Input that previewed before now returns an empty `previewToken` with a `guidanceMessage`. Partial parts of one type are not ambiguous. Closes `extract-type-preview-type-name-first-match`.
