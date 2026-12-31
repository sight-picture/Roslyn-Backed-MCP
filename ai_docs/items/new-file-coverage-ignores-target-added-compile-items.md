# new-file-coverage-ignores-target-added-compile-items — Allow new-file previews when a build target adds the Compile item

**row:** `new-file-coverage-ignores-target-added-compile-items` · **pri:** `Medium` · **size:** `S` · **verified:** `68a02f5a4e8c538e013d93f6ca7a5bf812f69391`

## Anchors

- `src/RoslynMcp.Roslyn/Services/TypeMoveService.cs`

## Acceptance

- [ ] A project whose Compile wildcard is declared inside a target gets a move preview, and a target that lists literal files still refuses; red-first test. No preview writes to the user tree.

## Evidence

- Reproduced by the PR 2522 implementer (`target-probe.log`): refused with guidance, no code loss. P1, reach L2, origin introduced by PR 2522. Cold reviewer found no smaller correct design: allowing whenever evaluation cannot see the source would silently drop code for literal target items. Workaround: declare the wildcard outside the target.
- Coverage rule: `Helpers/NewDocumentCompileCoverage.cs` (added by PR 2522).
