# ADR 0053 — A read input outside the configured roots is skipped with a warning

- **Status:** Accepted (2026-12-15)
- **Deciders:** repository maintainers; behavior and release class by operator ruling (2026-12-15)
- **Scope:** caller-supplied paths that a preview or verify tool reads in addition to its required inputs
- **Supersedes:** nothing. Applies the boundary of [ADR 0047](0047-remove-client-roots-narrowing.md)
- **Superseded by:** nothing

## Context

`ROSLYNMCP_SANCTIONED_ROOTS` is the only path boundary (ADR 0047). Some optional or derived file
inputs did not pass through it. Refusing them with a new error would change a stable tool's error
behavior.

## Decision

1. The services apply the host's existing root policy, including the fail-open opt-out and the
   per-workspace expansion grant, through one host-supplied validator.
2. An optional **read** input outside the roots is not read. The call succeeds and says so in an
   existing field:

| Tool | Field |
|---|---|
| `scaffold_test_preview`, `scaffold_first_test_file_preview` | `warnings` (batch scaffolding reports the same way) |
| `split_service_with_di_preview` | `warnings` |
| `verify_pragma_suppresses` | `reason`, `diagnosticFiresAtLineUnavailableReason` = `outside-configured-roots` |

3. A generated **write** destination outside the roots is refused with the existing root-boundary
   refusal before the filesystem is checked, so the answer does not depend on what exists there. The
   skip-and-warn rule covers reads only. Each tool that gained the refusal is experimental:

| Tool | Destination |
|---|---|
| `extract_interface_preview`, `extract_interface_cross_project_preview`, `dependency_inversion_preview`, `extract_and_wire_interface_preview` | interface file from `interfaceName` |
| `split_service_with_di_preview` | partition file from `partitions[].typeName` |
| `split_class_preview` | `newFileName` |
4. `apply_with_verify` revalidates its write set as the other apply routes do.
5. The text ships in a 5.x release as `Fixed` under the dated exception in
   [release-policy.md](../release-policy.md) § Compatibility Policy.

## Consequences

- A caller that pointed one of these inputs outside the roots now gets a result built without that
  file. To keep the old result, move the file under a configured root or add its directory to
  `ROSLYNMCP_SANCTIONED_ROOTS`.
- A preview naming a write destination outside the roots now fails instead of returning a token
  that `apply_composite` would refuse.
- Stable tools keep their response shapes and error categories.
