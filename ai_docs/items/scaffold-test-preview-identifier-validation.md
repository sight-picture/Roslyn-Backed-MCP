# scaffold-test-preview-identifier-validation — Validate caller type name as a C# identifier in scaffold_test_preview

**row:** `scaffold-test-preview-identifier-validation` · **pri:** `Medium` · **size:** `S` · **verified:** `76384871b90d6272449a9a0a8cc3570a23b79825`

## Anchors

- `src/RoslynMcp.Roslyn/Services/SingleTestScaffolder.cs:85`

## Acceptance

- [ ] `scaffold_test_preview` validates the derived simple type name with `IdentifierValidation.ThrowIfInvalidPublicIdentifier` before `Path.Combine` builds the test file path.
- [ ] Red-first test with a non-identifier input (e.g. `"123"`); ADR and migration note recorded for stable wire change.

## Evidence

- Impact P2, reach L3, origin pre-existing (`I5`, split from `generated-type-name-validation-and-collision`).
- `scaffold_test_preview` is `stable` (`ServerSurfaceCatalog.Orchestration.cs:22`); passing `"123"` currently succeeds when unresolved and free on disk, so refusing it turns a success into a thrown exception (major-only under `docs/release-policy.md` Rule 1).
