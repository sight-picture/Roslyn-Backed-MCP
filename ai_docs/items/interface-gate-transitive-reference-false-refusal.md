# interface-gate-transitive-reference-false-refusal — Check the interface compile gate against the transitive references MSBuild would supply

**row:** `interface-gate-transitive-reference-false-refusal` · **pri:** `Medium` · **size:** `M` · **verified:** `f1d54b2a8630f09cb0c916fed80e89d38cf9f95d`

## Anchors

- `src/RoslynMcp.Roslyn/Helpers/InterfacePreviewCompilationGate.cs`
- `src/RoslynMcp.Roslyn/Services/CrossProjectRefactoringService.cs:653` — `EnsureProjectReference` adds only the direct edge in memory.

## Acceptance

- [ ] Reproduce first: a cross-project extraction or dependency inversion whose added project has its own project reference that the compiled declaration needs. Close the row if the preview succeeds.
- [ ] If refused: the verification solution gets the reference closure (not written to any `.csproj`); red-first test per route.

## Evidence

- Trigger -> harm: an in-memory `AddProjectReference` does not carry transitive references, while a loaded workspace holds them as direct edges -> a valid preview may be refused.
- By source read, NOT reproduced. P2, reach L1, origin pre-existing, I5.

## Notes

- The move-type-to-project gate work plans a reference-closure step; reuse it once it lands.
