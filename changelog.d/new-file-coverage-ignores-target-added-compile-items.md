---
category: Fixed
---

- **Fixed:** Previews that move code into a new file are no longer refused when a build target adds the source file through a `Compile` wildcard that also matches the destination. Targets are read, not run, so a condition, a property or item-list reference, or a `Compile Remove` in a target still refuses the preview. (`new-file-coverage-ignores-target-added-compile-items`)
