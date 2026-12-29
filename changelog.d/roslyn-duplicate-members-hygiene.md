---
category: Changed
---

- **Changed:** Unified-diff truncation markers now use `# truncated:` instead of the internal `# FLAG-6A:` token. Also deletes test-only `WorkspaceManager.HasSession` (use `ContainsWorkspace`), the unwired `EnsureFreshForWritePreview` gate, identical `TypeScaffolder` stub-body branches, and dangling crefs / XML history walls on Roslyn helpers.
