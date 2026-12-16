# scaffold-test-static-invocation-dispatch — Dispatch scaffold invocations by method accessibility and staticness

**row:** `scaffold-test-static-invocation-dispatch` · **pri:** `Low` · **size:** `S` · **verified:** `09d4780ed5a7c8371936be9471688340bc3ef924`

## Anchors

- `src/RoslynMcp.Roslyn/Services/SingleTestScaffolder.cs:1528`
- `tests/RoslynMcp.Tests/ScaffoldingIntegrationTests.cs`

## Acceptance

- [ ] Compile single and batch output for public static Ping on a type with a public instance property and private static Ping on a static class. Use the declaring type for accessible statics and prevent direct inaccessible calls. Preserve reflection guidance and valid instance calls.

## Evidence

- L1 pre-existing P2 I5 at 09d4780e. SingleTestScaffolder.cs:1528,1551–1563,1575–1579,1626–1633 dispatches by type shape before checking private access. The first case emits subject.Ping() (CS0176), the second Type.Ping() (CS0122) despite the warning at :826–829. Independent of the placeholder assertion tail.

## Notes

L1 pre-existing P2 I5 at fcc47819. Include batch accessibility: BatchTestScaffolder.cs:268 omits testAssembly, disabling the accessibility gate at SingleTestScaffolder.cs:671-688. Verify a public class with internal static Ping without InternalsVisibleTo never yields a direct inaccessible call; compile generated files for visible and hidden members. Re-evaluate as multi-file scope.
