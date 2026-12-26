---
category: Maintenance
---

- **Maintenance:** Core and root Docker hygiene: drop the unused `NuGet.Frameworks` central pin, exclude `tests/` `samples/` `docs/` `ai_docs/` `skills/` from the Docker context, reuse `WorkspaceDiagnosticClassifier.IsBuildRequired`, replace internal timeout ctor checks with `InvalidOperationErrors.Internal`/`UnreachableException`, and replace unresolved Core XML crefs with in-assembly prose.
