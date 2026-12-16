---
category: Fixed
---
- **Fixed:** `change_type_namespace_preview` no longer refuses when a consumer reaches the type through a `global using` alias of an extern-qualified namespace declared in another file; it adds the missing `extern alias` directive to the edited file. Closes `relocation-global-alias-qualified-reference-refusal`.
