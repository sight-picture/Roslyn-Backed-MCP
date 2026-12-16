---
category: Fixed
---

- **Fixed:** `extract_method_preview` and `extract_shared_expression_to_helper_preview` now derive synthesized parameter nullability from the flow state where the moved code is entered: a proven non-null input is emitted non-null, a null-tested non-null input is widened to nullable, and genuinely nullable inputs stay nullable. Closes `extract-method-input-null-flow`.
