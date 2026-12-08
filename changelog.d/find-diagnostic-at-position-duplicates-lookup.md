---
category: Maintenance
---

- **Maintenance:** `PreviewCodeFixAsync` now locates diagnostics through the shared `DiagnosticDocumentLookup` and `ICompilationCache` instead of a private uncached compile path. Closes `find-diagnostic-at-position-duplicates-lookup`.