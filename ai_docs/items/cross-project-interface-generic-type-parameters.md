# cross-project-interface-generic-type-parameters — Preserve generic parameters in extracted interfaces

**row:** `cross-project-interface-generic-type-parameters` · **pri:** `Medium` · **size:** `M` · **verified:** `847d7f94a4f3565da05208010a1397da04f1047f`

## Anchors

- `src/RoslynMcp.Roslyn/Services/InterfaceMemberProjector.cs:188` (`Strip`), `:245` (`InheritedConstraints`) — method type parameters and constraints already carry over (PR #1875); enclosing-type parameters do not.
- `tests/RoslynMcp.Tests/InterfaceMemberProjectorTests.cs`
- `tests/RoslynMcp.Tests/CrossProjectRefactoringIntegrationTests.cs`

## Acceptance

- [ ] Preserve required source/enclosing declaration type parameters and constraints plus generic method type parameters/constraints in emitted interfaces and bound uses.
- [ ] Cover used/unused/constrained parameters with actual compilation and original binding/trivia preservation; do not replace support with blanket refusal.

## Evidence

- Source audit at main `fc5bb88676214a942daa727c7ca88ac8dd34b61c`. CreateInterfaceCompilationUnit builds InterfaceDeclaration modifiers and members without TypeParameterList or constraint clauses.
- Source: closed PR #1806 head `d333c2e9`, kept by GitHub as `refs/pull/1806/head` (archive branch and tag deleted 2026-10-27). No build/test ran in this content audit; historical receipts are not current runtime qualification.

## Notes

2026-10-28 PR #1875: method type parameters and their constraints (including override-inherited ones) carry over. Remaining delta: type parameters of the enclosing source type (class Repo<T>) are not declared on the interface, so members using T still do not bind.

2026-11-17 screen at c705e2e1. Decompose the experimental-only sweep across both arity-zero declaration emitters, constructed base and usage references, dependency inversion, and extract-and-wire. Keep exact constructed arguments and transitive constraints. Qualify introduced high-fanout review limits and current-major shared apply behavior before selecting a complete slice.

2026-12-24: plan cold-reviewed clean (one amendment round); 15-file size approved by operator 2026-12-24; NOT implemented (run closed on operator request). Line anchors re-checked at 359630c7.

### Decisions

- Scope: this row only; `interface-projector-matrix-gaps` is excluded. Its "generic source type" matrix item is covered by these tests; note that on it at close.
- Release class: patch/minor `Fixed`. All touched routes are experimental.
- Declare only the enclosing-chain type parameters (outermost first) that the projected contract uses, closed over their constraints. Unused ones stay undeclared, so current arity-0 output is unchanged.
- One record (ordered nesting depth/ordinal slots, `Arity`, `ArgumentsFor(INamedTypeSymbol)`) drives declaration, conflict check, base list and usage rewrites.
- `TypeNamespaceWalker.Enumerate` (`Helpers/TypeNamespaceWalker.cs:23`): a type parameter does `yield return` then `yield break` (falling through recurses through `ContainingType` and overflows the stack). `Collect` and `ReferencedTypes` filter type parameters out; `TypeNamespaceWalkerTests.Skips_Type_Parameter_Symbols` stays green. No second walker. `ScopeQualifier` also records a type parameter named in a default or attribute argument (`nameof(T)`).
- One `InterfaceMemberProjector` method builds the whole interface declaration for both emitters (`Services/InterfaceExtractionService.cs:88`, `Services/CrossProjectRefactoringService.cs:1008`). Constraint clauses come from the declaring syntax of any partial part, through the existing `ScopeQualifier`; record constraint types for usings and project references.
- `InterfaceNullableProjection`: nullable slots for type-level and method-level constraint clauses, including keyword `class`/`class?` (slot on the token, state from `ReferenceTypeConstraintNullableAnnotation`). Confirm the method case red before changing it.
- Conflict lookup never ignores arity; keep the signatures of `ValidateNoConflictsAsync` and `CreateInterfaceExtractionSolutionAsync` (construction ratchet). Standalone: arity 0 keeps today's path (`InterfaceExtractionService.cs:265`); arity > 0 calls `DetectExistingTypeConflictAsync` (`CrossProjectRefactoringService.cs:958`, make internal) with the backtick-arity name. Both cross-project builders (`:232`, `:1140`) check after projection with the final arity, so a type with no projectable member and a conflicting name reports "no members".
- `GeneratedInterfaceReference.Spell`/`TryCreate` (`:35`) take type arguments and verify definition and arguments. Reuse original type-argument syntax when it maps 1:1, else spell from symbols with nullable annotations.
- `ImplementedInterfaceContract` (`:14`): match the requested arity and require type arguments equal to the slots.
- `SiblingInterfaceRepin.FindRebound` (`:266`): scan `SimpleNameSyntax` of the generated arity; captured generic references hit the existing non-generic refusal.
- `ConcreteUsageRewriter` (`:25`): accept `SimpleNameSyntax`.
- DI wiring (`Helpers/DiRegistrationBinding.cs`, insert near `:163`): spell the interface per registration from its implementation argument; at arity 0 the inserted text stays byte-identical.
- Dependency inversion (`CrossProjectRefactoringService.cs:405`): constructed spelling, and keep `?` on the replaced parameter type.

### Review amendments (part of the plan)

- A1: the walker yield-break rule above.
- A2: the existing test `InterfacePreviewCompilationGateTests.Standalone_Projection_With_Enclosing_Type_Constraint_Refuses_Before_Preview` asserts the bug. Its source becomes a green case; its refusal assertions move to a `file class Helper` used by `file class RefService { public void Use(Helper value) ... }` (CS0246; trigger compiled in scratch, tool route not run).
- A3/A5: the conflict-lookup rules above, including both cross-project builders.
- A4: both emitters pass the whole interface declaration to `BuildRequiredExternAliases` (`InterfaceExtractionService.cs:239`, `CrossProjectRefactoringService.cs:1021`) so a constraint-only extern alias is emitted.
- A6: each behavior change is tested and named in the changelog: generic sources preview instead of refusing; `replaceUsages` rewrites `Repo<int>` spellings and may now refuse through the compile gate; dependency inversion keeps `?` also for non-generic sources; arity-0 DI text unchanged.
- A7: qualify each constraint clause and attribute list with the semantic model of its own tree; gather type parameter attributes from all partial parts, then apply `ContractAttributes`.

### Files (15; one PR)

- Production: `Helpers/InterfaceTypeParameters.cs` (new), `Services/InterfaceMemberProjector.cs`, `Helpers/TypeNamespaceWalker.cs`, `Helpers/InterfaceNullableProjection.cs`, `Services/InterfaceExtractionService.cs`, `Services/CrossProjectRefactoringService.cs`, `Helpers/GeneratedInterfaceReference.cs`, `Helpers/ImplementedInterfaceContract.cs`, `Helpers/SiblingInterfaceRepin.cs`, `Helpers/ConcreteUsageRewriter.cs`, `Helpers/DiRegistrationBinding.cs`, `Services/ExtractAndWireOrchestrator.cs` (all under `src/RoslynMcp.Roslyn/`).
- Tests and notes: `tests/RoslynMcp.Tests/InterfaceGenericExtractionTests.cs` (new, extends `InterfaceRouteTestBase`), `tests/RoslynMcp.Tests/InterfacePreviewCompilationGateTests.cs`, `changelog.d/cross-project-interface-generic-type-parameters.md`.
- A split along declaration then consumer rewrites was rejected: the first half would accept generic sources while `replaceUsages` silently skips them.

### Tests (red first; every green case compiles the pending solution)

- Used and constrained parameters declared on all four routes, plus nested `Outer<TO>.Repo<TI>`, a constraint naming a second parameter, and a `nameof(T)` default; unused parameter stays undeclared.
- `replaceUsages` retypes plain, `?`, alias and nested constructed usages with arguments and trivia; an arity-0 interface on a generic source retypes `Repo<int>`; an unextracted member call is refused.
- Dependency inversion: `Repo<int>`, `Repo<int>?`, and `Service?` on a non-generic source.
- DI wire: `AddScoped<Repo<Order>>()` spells the arguments; arity-0 inserts exactly `global::Ns.IRepo, `.
- Same-arity name conflict and captured reference refusals; already-implemented `Repo<T> : IRepo<T>` is a no-op.
- Constraint nullable context in a nullable-disabled receiver; constraint-only extern alias (both emitters); partial type with constraint and attribute on the non-selected part.
- Validation filter: `Interface|CrossProject|ExtractAndWire|TypeNamespaceWalker|InvalidOperationConstructionRatchet`.
