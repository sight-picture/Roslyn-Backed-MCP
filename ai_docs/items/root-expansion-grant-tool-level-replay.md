# root-expansion-grant-tool-level-replay — Replay the root-expansion grant in tool-level path validation

**row:** `root-expansion-grant-tool-level-replay` · **pri:** `Medium` · **size:** `L` · **verified:** `ed35ec1bda3ec973c9084452a2024808cffb0a22`

## Anchors

- `src/RoslynMcp.Host.Stdio/Tools/EditTools.cs:46`
- `src/RoslynMcp.Host.Stdio/Tools/MultiFileEditTools.cs:61`
- `src/RoslynMcp.Host.Stdio/Tools/FileOperationTools.cs:40`
- `src/RoslynMcp.Host.Stdio/Tools/AnalysisTools.cs:160`
- `src/RoslynMcp.Host.Stdio/Tools/CodeActionTools.cs:47`
- `src/RoslynMcp.Host.Stdio/Tools/FlowAnalysisTools.cs:36`
- `src/RoslynMcp.Host.Stdio/Tools/OperationTools.cs:36`
- `src/RoslynMcp.Host.Stdio/Tools/SuppressionTools.cs:56`

## Acceptance

- [ ] Every workspace-scoped tool path check applies the same grant as ToolDispatch; a test loads with expansion and calls one tool per file.

## Evidence

- I5: P2, reach L2, origin pre-existing. Fails closed. Source read: ValidatePathAgainstRootsAsync defaults expandSanctionedRoots to false; SuppressionTools.cs:99-101 passes it.
