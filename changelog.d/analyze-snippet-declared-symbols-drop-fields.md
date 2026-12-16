---
category: Fixed
---

- **Fixed:** `analyze_snippet` now lists field and event variables, enums, delegates and other omitted members. `document_symbols` now includes nested enums and delegates, field-like events, indexers, finalizers and operators in source order. Closes `analyze-snippet-declared-symbols-drop-fields` and `document-symbols-member-kinds-omitted`.
