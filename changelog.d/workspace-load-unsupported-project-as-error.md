---
category: Fixed
---

- **Fixed:** A solution project that Roslyn cannot open because of its file extension (for example `.wixproj`, `.vcxproj` or `.vcxitems`) is now reported as a skipped project, `WORKSPACE_FAILURE` at `Info` with `filePath`, instead of an `Error` that made `isReady` false; it stays `Error` while a loaded project's `ProjectReference` to it is unresolved, and a retained fork containing a skipped project is no longer refused. Closes `workspace-load-unsupported-project-as-error`.
