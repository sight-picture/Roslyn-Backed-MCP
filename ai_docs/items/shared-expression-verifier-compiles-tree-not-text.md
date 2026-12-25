# shared-expression-verifier-compiles-tree-not-text — Verify the shared-expression projection from reparsed text

**row:** `shared-expression-verifier-compiles-tree-not-text` · **pri:** `Medium` · **size:** `M` · **verified:** `5a8f8bda0928a4113ad2ffcf011a1067f00583b8`

## Anchors

- `src/RoslynMcp.Roslyn/Helpers/SharedExpressionProjectionVerifier.cs` — `VerifyNoIntroducedErrorsAsync`.
- `src/RoslynMcp.Roslyn/Services/ExtractMethodService.cs:986`

## Acceptance

- [ ] A projection whose written text does not compile or binds differently from its tree issues no token; a test that fails on current code covers it.

## Evidence

- Trigger -> harm: a generated node that loses a verbatim prefix or needed parentheses in text -> preview token, applied source does not compile.
- P2, reach L2, origin pre-existing, I5. Witness was the query-keyword local on the pre-PR-2461 base; PR 2461 fixed that escaping case, so no current repro on main.
