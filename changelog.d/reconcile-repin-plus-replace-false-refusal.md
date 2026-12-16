---
category: Fixed
---

- **Fixed:** `extract_interface_preview` (`replaceUsages`) and `dependency_inversion_preview` no longer refuse a linked consumer file as "changed in different ways" when every copy was re-pinned and only one copy was then retyped. That retyped text is written to every copy. Copies retyped differently are still refused.
