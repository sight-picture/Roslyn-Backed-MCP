# move-file-preview-cross-project-no-compile-check — Check the destination compile in cross-project move_file

**row:** `move-file-preview-cross-project-no-compile-check` · **pri:** `Medium` · **size:** `M` · **verified:** `32ea454ac03cc0df40a93116b2305983a5122ad1`

## Anchors

- `src/RoslynMcp.Roslyn/Services/FileOperationService.cs:167` — adds the document to the destination with no diagnostic or activation check.
- `src/RoslynMcp.Roslyn/Services/FileOperationService.cs:174` — token store.

## Acceptance

- [ ] A move into a project where the file does not compile, or its declarations become disabled, returns an empty token with guidance.
- [ ] The new refusal on this stable tool is classified under `docs/release-policy.md`.

## Evidence

- Trigger: the destination lacks a reference, language version or symbol the file needs. Harm: apply breaks the build or drops the type. P2, L2, origin pre-existing, I-row I5. By reading, not reproduced. Producer named by `preview-stores-without-compile-delta-audit`.
