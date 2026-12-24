---
category: Fixed
---

- **Fixed:** `split_class_preview` and `split_service_with_di_preview` now repeat a conditional namespace header (directives inside the name, or alternative `namespace` lines) in the files they create, so the split type keeps one identity in every build configuration. Both now refuse a type whose namespace nesting or braces differ between build configurations (a guard around the whole declaration is not affected): `split_class_preview` returns an empty `previewToken` with `guidanceMessage`, `split_service_with_di_preview` returns its refusal error. `split_service_with_di_preview` also omits a DI-registration delta, with a warning, when the delta would need the conditional namespace spelled out. (`split-namespace-alternate-configuration`)
