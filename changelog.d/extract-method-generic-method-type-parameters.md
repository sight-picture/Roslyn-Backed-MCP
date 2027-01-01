---
category: Added
---

- **Added:** `extract_method_preview` and `extract_shared_expression_to_helper_preview` accept code that uses a method type parameter: the new method declares it with its constraints and every rewritten call passes it. A type parameter that has attributes is refused with "the extracted code uses the type parameter 'T', whose attributes the new method would not keep".
