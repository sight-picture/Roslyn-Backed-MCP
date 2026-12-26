# ADR 0055 — Central package reads follow the configured roots, and a refused removal says why

- **Status:** Accepted (2026-12-25)
- **Deciders:** repository maintainers; behavior and release class by operator ruling (2026-12-25)
- **Scope:** `Directory.Packages.props` reads and consumer searches of the central package tools and `add_package_reference_preview`; the refusal text of `remove_central_package_version_preview`
- **Supersedes:** nothing. Applies the boundary of [ADR 0047](0047-remove-client-roots-narrowing.md) and extends [ADR 0053](0053-out-of-root-inputs-skipped-with-warning.md)
- **Superseded by:** nothing

## Context

`ROSLYNMCP_SANCTIONED_ROOTS` is the only path boundary (ADR 0047). The central package tools did
not apply it to the nearest `Directory.Packages.props` above the loaded solution, nor to every
directory and link their consumer search reached. Separately,
`remove_central_package_version_preview` answered "not found" for ids that are declared but that it
cannot edit.

## Decision

1. Every read of `Directory.Packages.props` by these tools passes the configured-root check first.
   There is no exemption for a file that enables central package management.
2. A consumer search covers a directory only when the file that anchors it and the directory both
   pass the check. A file or directory link under it is followed only when its target passes.
3. A skipped path is reported in an existing field or by the existing root-boundary refusal:

| Tool | Tier | When a needed path is outside the roots |
|---|---|---|
| `remove_central_package_version_preview` | stable | `warnings` or `guidanceMessage`; no token for a declaration in that file |
| `add_package_reference_preview` | stable | empty `previewToken` with `guidanceMessage` when only that file could tell whether the project is centrally managed |
| `add_central_package_version_preview` | experimental | root-boundary refusal |
| `migrate_package_preview` | experimental | root-boundary refusal, or a refusal when only that file could tell a project's policy; `warnings` for a kept old version |

4. `remove_central_package_version_preview` answers a declared id it cannot remove with "was not
   removed" and the reason in `guidanceMessage`: several declaring files, a file that is not
   `.props`/`.targets`, one in the package folder, outside the configured roots or outside the
   directories the tool edits, a missing file, a property or list value instead of a literal
   `Include`/`Update`, or a repeated declaration. A wildcard `Include` declares no package version,
   so "not found" stays correct for it.
5. Both changes ship in a 5.x release as `Fixed` under the dated exceptions in
   [release-policy.md](../release-policy.md) § Compatibility Policy.

MSBuild evaluation, which loading a workspace also performs, imports files wherever the build
imports them. This decision does not change that.

## Compatibility

| Area | Effect |
|---|---|
| Response shapes; new error categories | Unchanged; none |
| Error categories, stable tools | Unchanged |
| Error categories, experimental tools | `add_central_package_version_preview` and `migrate_package_preview` can answer the root-boundary refusal (`InvalidArgument`) where they succeeded or answered `InvalidOperation`; `migrate_package_preview` can also answer `InvalidOperation` where it succeeded |
| Stable text | New `warnings` and `guidanceMessage` text |
| Previously successful previews | May now return an empty `previewToken` |
| Previous errors ("not enabled", `Directory.Packages.props` not found) for a declared id | Now success with `guidanceMessage` |
| Protocol eras | Both observed on the raw wire before and after |

## Migration

- To keep the earlier result, add the directory holding the file to `ROSLYNMCP_SANCTIONED_ROOTS`
  or move the file under a configured root. Otherwise edit the file directly.
- Treat an empty `previewToken` as "nothing to apply" and read `guidanceMessage` and `warnings`.
