---
category: Fixed
---

- **Fixed:** Previews that move code into a new file are no longer refused when a build target adds the source file through a `Compile` wildcard that also matches the destination. Targets are read, not run. The wildcard counts only in a target that is `BeforeCompile` or names it or `CoreCompile` in `BeforeTargets`, with no condition on the target, item group or item. A property or item-list reference in the wildcard, or a `Compile Remove` in any project target, still refuses the preview. (`new-file-coverage-ignores-target-added-compile-items`)
