---
category: Fixed
---

- **Fixed:** Interface extraction previews no longer fail on a `nameof` in a default value or attribute argument that names a member the interface does not carry, keep contract attributes written on the implementing part of a partial member, and add no `using` for an attribute they do not emit; cross-project extraction no longer copies a `global using` alias into the new file as global (`interface-projector-matrix-gaps`).
