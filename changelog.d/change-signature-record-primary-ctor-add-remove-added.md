---
category: Added
---

- **Added:** `change_signature_preview` supports `op=add` and `op=remove` on positional `record` and `record struct` types, rewriting every construction site; an edit that would break or redirect a use of a synthesized property or `Deconstruct` is refused, and the preview warns what the record's shape change means. Closes `change-signature-record-primary-ctor-add-remove`.
