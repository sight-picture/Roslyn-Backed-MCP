---
category: Maintenance
---

- **Maintenance:** Remove unused `GetDocumentOrThrow` / `SymbolsToLocationsAsync` helpers, correct `IWorkspaceManager` status XML (lock-free reads; `WorkspaceNotFoundException` / `WorkspaceEvictedException`), route the editorconfig coordinator DI miss through `InvalidOperationErrors.Internal`, and trim backlog-slug comment prefixes in the Roslyn preview/workspace path.
