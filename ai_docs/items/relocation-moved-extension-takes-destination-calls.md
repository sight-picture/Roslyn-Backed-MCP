# relocation-moved-extension-takes-destination-calls — Refuse a namespace move that lets an extension take over destination calls

**row:** `relocation-moved-extension-takes-destination-calls` · **pri:** `Medium` · **size:** `M` · **verified:** `b429219eded2f022b7ee22676d69799a37372e7a`

## Anchors

- `src/RoslynMcp.Roslyn/Services/NamespaceRelocationService.cs:916`

## Acceptance

- [ ] change_type_namespace_preview refuses or repairs a move that rebinds a call in code already in the destination namespace.

## Evidence

- Trigger -> harm: moved static class declares an extension that binds better than one destination code calls today -> silent rebind.
- Call path: only bindings marked selected are re-checked outside moved code. P2, reach L2, origin pre-existing, I5. NOT VERIFIED by a run (PR 2557 review).
