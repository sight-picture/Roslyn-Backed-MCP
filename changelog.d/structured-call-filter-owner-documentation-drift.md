---
category: Maintenance
---

- **Maintenance:** Point stale structured-call comments at their live owners (`StructuredWorkspaceResolver`, `StructuredDispatchPipeline`, `StructuredResultProjector`, `StructuredCallElicitationCoordinator`) instead of `StructuredCallToolFilter`; `remove_dead_code_preview` now documents that `removeEmptyFiles` keeps files holding types, members, assembly/module attributes or `#if`-disabled text; drop the unconsumed `ci-backstop` comment from `ci.yml`. Closes `structured-call-filter-owner-documentation-drift`, `dead-code-remove-empty-files-description`, `ci-yml-ci-backstop-comment-dead`.
