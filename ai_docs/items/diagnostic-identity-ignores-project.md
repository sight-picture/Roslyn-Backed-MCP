# diagnostic-identity-ignores-project — Key verify diagnostics by project as well as file and line

**row:** `diagnostic-identity-ignores-project` · **pri:** `Medium` · **size:** `S` · **verified:** `e8bff1bdf19378bf50c01d1a477e58eff780536d`

## Anchors

- `src/RoslynMcp.Roslyn/Helpers/DiagnosticIdentitySet.cs:55` — `FormatIdentity` keys on `id|file|line`.

## Acceptance

- [ ] An edit that adds error X at line N in project B of a linked file is reported although project A already had X at line N.

## Evidence

- Harm: verify reports clean. P2, L2, pre-existing, I5. Call path read, not reproduced.
