# move-type-linked-source-leaves-compilation — Keep a type moved out of a linked source file in the compilation

**row:** `move-type-linked-source-leaves-compilation` · **pri:** `Medium` · **size:** `S` · **verified:** `b402c906866e2e82e2c8c234bde5e5719cab1ad2`

## Anchors

- `src/RoslynMcp.Roslyn/Services/TypeMoveService.cs`

## Acceptance

- [ ] Keep a type moved out of a linked source file in the compilation; a test that fails on current code covers it.

## Evidence

- Reach, priority, origin: P1, L2, pre-existing.
- Planner repro: only shared files changed, csproj unchanged; not compile-checked.
