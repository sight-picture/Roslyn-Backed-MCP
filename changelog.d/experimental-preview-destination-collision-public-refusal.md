---
category: Fixed
---

- **Fixed:** `split_service_with_di_preview` and `parameter_object_preview` now explain why they refuse an occupied destination (or, for `parameter_object_preview`, an existing DTO type) instead of returning a generic error, and compare file paths with the platform's case rules. Closes `experimental-preview-destination-collision-public-refusal`.
