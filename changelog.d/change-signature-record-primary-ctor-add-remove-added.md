---
category: Added
---

- **Added:** `change_signature_preview` supports `op=add` and `op=remove` on positional `record` and `record struct` types, rewriting every construction site; an edit that would break or redirect a use of a synthesized property or `Deconstruct` (including through a derived record, an interface or a `dynamic` receiver) is refused, and the preview warns what the record's shape change means. A struct keeps its type documentation when the edit moves a `method:` attribute, and removing an attributed parameter from any supported declaration no longer fails verification. Closes `change-signature-record-primary-ctor-add-remove`.
