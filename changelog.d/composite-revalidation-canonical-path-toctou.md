---
category: Changed — BREAKING
---

- **Changed — BREAKING:** `CompositeWriteSetAdmission` now returns `Task<IReadOnlyList<string>>` with link-resolved canonical write-set paths remapped before composite disk writes. Closes `composite-revalidation-canonical-path-toctou`.