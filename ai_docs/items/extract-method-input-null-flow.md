# extract-method-input-null-flow — Preserve proven non-null inputs when extracting statements

**row:** `extract-method-input-null-flow` · **pri:** `Low` · **size:** `S` · **verified:** `ce0292cbc16cf4ba0f5976fed6153b39c3ff0e4c`

## Anchors

- `src/RoslynMcp.Roslyn/Services/ExtractMethodService.cs:271-275`
- `tests/RoslynMcp.Tests/ExtractMethodTests.cs`

## Acceptance

- [ ] Extract after a null-coalescing throw. Compile the result with nullable warnings enabled and prove the new parameter preserves non-null flow without suppressions. Preserve genuinely nullable input paths.

## Evidence

- L1 pre-existing P2 I5. At 3d265453, extract_method_preview on TypeMoveService.cs:31:9–55:10 emitted `CompilationUnitSyntax? sourceRoot` followed by `sourceRoot.DescendantNodes()` after a guard at line 29. DataFlowsIn uses GetSymbolType without the guard flow state. This can introduce CS8602.
