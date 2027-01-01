---
category: Fixed
---

- **Fixed:** `scaffold_test_preview` and `scaffold_first_test_file_preview` now read a sibling test file with the project's preprocessor symbols. Usings, class attributes and test names under an active `#if` are picked up, and test names from inactive branches are no longer sampled.
