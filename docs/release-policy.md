# Release Policy

For day-to-day agent execution flow, start from `AGENTS.md`. This document defines release gates and compatibility rules.

## Production-Ready Definition

A release is production-ready when all of the following are true:

- the stable contract in `docs/product-contract.md` matches `roslyn://server/catalog`
- `dotnet build RoslynMcp.slnx --nologo` succeeds
- `dotnet test RoslynMcp.slnx --nologo` succeeds
- `eng/verify-release.ps1` succeeds and writes publish hashes
- CI passes on the protected branch
- dependency audit output has been reviewed for vulnerable packages
- for material tool/resource/prompt surface or tiering changes, the latest `*_mcp-server-surface-test.md` run in the repository-root `audit-reports/` directory (produced by the `mcp-server-surface-test` skill) has been reviewed

## Compatibility Policy

- Stable tools, prompts, and resources keep backward-compatible request and response shapes within a release line, except as Corrections And Security Removals allows.
- Experimental entries may change faster and can be promoted, renamed, or removed in a future minor release.
- Preview/apply tokens from the solution-snapshot preview stores are stable only within one running server instance and workspace version.
- Composite preview tokens (redeemed by `apply_composite`) are not bound to the workspace version, in memory or persisted: workspace lifecycle, target-file fingerprints ([ADR 0033](decisions/0033-composite-preview-source-fingerprints.md)) and the preview TTL govern them, and each token redeems once. With `ROSLYNMCP_PREVIEW_PERSIST_DIR` set, composite records are also written to disk, bound to the loaded solution path ([ADR 0032](decisions/0032-persisted-composite-token-workspace-identity.md)). Redemption by another server process is not yet a supported client contract: it awaits two-host evidence (`composite-token-cross-host-closeout` in `ai_docs/backlog.md`), and ADR 0033 records a residual window for edits made before the preview's snapshot.
- Protocol-version-specific fields, methods, capabilities, and error codes must be selected from the
  negotiated or request-scoped protocol context. Product version is never a protocol-version proxy.
- Correcting a non-conforming stable wire shape, or changing a stable error category or published
  message text, is a breaking change when a client could depend on the old behavior. Record the decision and
  migration, ship it in a major release, and cover every supported protocol era on the raw wire. Only Rule 1 and Rule 2 in Corrections And Security Removals, and the dated operator exceptions recorded in this list, ship in a minor; removing other sensitive detail (secrets, stack traces) and any change not qualifying under either rule stays a major change.
- Additive completeness/status fields are minor-version compatible only when existing fields retain
  their meaning and the advertised schema permits the addition. Consumers must ignore unknown fields.
- A stable tool that starts accepting input it previously refused, with an unchanged success shape, is additive: it ships in a minor as `Added` with a changelog note. The removed refusal text is not a contract clients may depend on (operator ruling 2026-11-21).
- An optional diagnostic field added to an existing tool error envelope, with the error category, message and every existing field unchanged, is additive: it ships in a minor as `Added` with a changelog note. Rule 1's example of a major added field (`partial`) concerns success-response shapes; error envelopes advertise no output schema and consumers must ignore unknown fields (operator ruling 2026-12-09).
- Exception, scoped to one failure: on a process's first `workspace_load` of a workspace whose global.json pins an SDK the server cannot resolve, with the server's working directory inside that workspace, the envelope moves from a generic `InvalidOperation` to the `InternalError` envelope with `unresolvedSdk` that the server already returns for the same failure from any other working directory. Converging two envelopes for one failure onto the released shape ships in a minor (operator ruling 2026-12-10; [ADR 0052](decisions/0052-host-rolls-forward-to-newest-runtime.md)). It sets no precedent for other category changes.
- Exception, scoped to the configured-root check skipping a path: these fields may carry new text saying the path was not read or checked, with unchanged shape and error categories: `scaffold_test_preview.warnings`, `verify_pragma_suppresses.reason` and `.diagnosticFiresAtLineUnavailableReason` (new value `outside-configured-roots`), `scaffold_first_test_file_preview.warnings`, `split_service_with_di_preview.warnings`. It ships in a 5.x release as `Fixed` (operator ruling 2026-12-15; [ADR 0053](decisions/0053-out-of-root-inputs-skipped-with-warning.md)). It covers only this root-check skip text.
- A new refusal returned as an empty `previewToken` plus `guidanceMessage` (no throw, no new field or error category) on a stable preview tool, for input that previously previewed successfully, ships in a 5.x release as `Fixed`. It refines Rule 1 in Corrections And Security Removals. The changelog fragment names the refusal and the input shape, and the ADR 0041 before/after wire evidence applies (operator ruling 2026-12-23).
- A preview whose review is truncated is refused at apply by default; the caller gets an explicit `force` option to apply it anyway (operator ruling 2026-12-25).
- Exception, scoped to `remove_central_package_version_preview`: a new `warnings` entry saying a project could not be evaluated / the scan is incomplete ships in 5.x as `Fixed` (operator ruling 2026-12-25).
- Exception, scoped to the configured-root check on central package reads: `add_package_reference_preview` and `remove_central_package_version_preview` may say in `warnings` or `guidanceMessage` that a path was not read, may return an empty `previewToken` where they previously returned one, and may answer with `guidanceMessage` where they previously failed (not enabled, `Directory.Packages.props` not found). Shapes and error categories are unchanged. It ships in a 5.x release as `Fixed` (operator ruling 2026-12-25; [ADR 0055](decisions/0055-central-package-reads-follow-configured-roots.md)).
- Exception, scoped to `remove_central_package_version_preview`: a declared version it cannot remove may be answered "was not removed" with the reason in `guidanceMessage` instead of "not found" or an error, with unchanged shape and error categories. It ships in a 5.x release as `Fixed` (operator ruling 2026-12-25; [ADR 0055](decisions/0055-central-package-reads-follow-configured-roots.md)).
- Exception, scoped to the rename behavior comparison on `rename_preview`: a new `warnings` entry saying which projects were not checked (not C#, not compiling, or referencing one that does not compile) ships in 5.x as `Fixed`, with unchanged shape and error categories (operator ruling 2026-12-30).
- Exception, scoped to `extract_type_preview`: a thrown refusal for input that previously previewed successfully, when extracting the members would lose, or cannot be shown to preserve, reflection, `dynamic`, `nameof` or `[UnsafeAccessor(Name = ...)]` behavior, ships in 5.x as `Fixed`. The error category stays `InvalidOperation`; `exceptionType` may carry a new subtype name. The changelog fragment names the refusal and the input shape, and the ADR 0041 before/after wire evidence applies (operator ruling 2026-11-20, confirmed 2026-12-31; `UnsafeAccessor` names added 2026-12-31).
- A security correction may omit the normal deprecation window when retaining the behavior would leak
  secrets or sensitive implementation detail; the ADR and migration note must explain the exception. Rule 2 also lifts the major-release requirement for a defined subset.

## Versioning And Deprecation

- Use semantic versioning for the published host artifact.
- Adding stable tools/resources/prompts is a minor-version change.
- Breaking a stable request/response contract is a major-version change, except Rule 1 and Rule 2 in Corrections And Security Removals.
- Experimental-surface changes must still be called out in release notes.
- Deprecate stable entries for at least one minor release before removal.

## Corrections And Security Removals

[ADR 0041](decisions/0041-stable-corrections-and-security-exception.md) records these two rules. They, and the dated operator exceptions recorded under Compatibility Policy, are the only cases where a stable-contract change ships in a 5.x minor release. No major release is scheduled; a row that fails both rules stays major-only until one is.

- **Rule 1, corrections are minor.** A fix to a stable tool that keeps the response shape and error categories and only replaces an incorrect result with the correct one ships in a minor release as `Fixed` with a changelog note. A new or changed shape, error category, or published message text is a major change. Example: a count that omitted partial-class members now includes them, same fields and types, so it is Rule 1; a fix that adds a `partial` field or turns a success into a thrown `InvalidOperation` is major. Turning a silently wrong success into a `Success:false` refusal carried in the existing response fields is Rule 1 ([ADR 0043](decisions/0043-refusal-in-dto-is-a-correction.md)).
- **Rule 2, removing leaked caller input in a minor.** Removing caller input, paths, or filter text that a stable response or documented log event exposes may ship in a minor release with an ADR and a migration note, with no deprecation window. Rule 2 overrides the response-shape rule only for the leaked datum itself. Allowed: drop the field that carries it, or redact its value; a redacted value must still satisfy the advertised output schema (otherwise it is a shape change and major). Replacement text for a redacted published message is permitted. Everything else in that response stays major, as does removing sensitive detail outside this scope (secrets, stack traces). Example: a refusal that echoes the caller's filter string drops the string from the message (Rule 2); the same PR also renaming its error category is major.
- **Who classifies.** The implementing agent qualifies each row against both rules with before/after wire evidence (raw request and response captured on the base commit and on the change, every supported protocol era). A row that fails Rule 1 and does not qualify for Rule 2 is re-parked as major-only with the evidence quoted in the row.

## Tool-Surface Consolidation

- Planned preview/apply tool merges are retired ([ADR 0050](decisions/0050-retire-tool-surface-consolidation.md)); no consolidation is pending. A future proposal needs its own ADR under ADR 0009.
- [ADR 0009](decisions/0009-tool-surface-policy.md) defines formatting, text-edit,
  code-transform, file-lifecycle, and project-file risk buckets for preview/apply families.
- Consolidate apply routes only within one risk bucket; cross-bucket apply merges are prohibited.
- No deprecated alias exists since 5.0.0 ([ADR 0011](decisions/0011-v5-major-release-contract.md)). If a future change introduces one, keep it callable for at least one released minor version, and remove it only in the next major release with a migration note naming the canonical replacement.

## SDK And Protocol Migration Records

- [ADR 0003](decisions/0003-sdk-2x-wire-compatibility.md) records the direct
  `ModelContextProtocol` 1.4.1→2.1.0 adoption, evaluated intervening releases, dual-era wire
  decisions, breaking-correction migrations, and the distinction between SDK and RoslynMcp versions.
- [ADR 0006](decisions/0006-modelcontextprotocol-2-2-servicing.md) records the
  `ModelContextProtocol` 2.1.0→2.2.0 servicing review, confirms that the separate ASP.NET Core
  hybrid-session feature is outside this stdio product, and retains both supported protocol eras
  without a consumer migration.
- [ADR 0031](decisions/0031-modelcontextprotocol-2-3-servicing.md) records the
  `ModelContextProtocol` 2.2.0→2.3.0 servicing review: the nullable client `ServerInfo` and
  registration-order listing corrections need no RoslynMcp change, HTTP/SSE/OAuth changes are outside
  this stdio product, and both protocol eras are retained without a consumer migration. It moves
  ADR 0007's later Tasks adoption to the exact 2.3.0 / 2.3.0 pair.
- [ADR 0051](decisions/0051-modelcontextprotocol-2-4-servicing.md) records the
  `ModelContextProtocol` 2.3.0→2.4.1 servicing review: advertised output schemas and structured
  results are unchanged on both protocol eras, output schemas must be object-rooted because the
  SDK passes a producer-owned result through unchanged and the legacy schema SDK 2.4 advertises for
  a non-object tool admits no `{ result: ... }` envelope, and both protocol eras are
  retained without a consumer migration. It moves ADR 0007's later Tasks adoption to the exact
  2.4.1 / 2.4.1 pair.
- [ADR 0054](decisions/0054-modelcontextprotocol-2-5-servicing.md) records the
  `ModelContextProtocol` 2.4.1→2.5.0 servicing review: the SDK's dependency floors move to the
  11.x line, an unpaired surrogate escape in `requestState` or modern-era request metadata is now
  refused with `InvalidParams` instead of `InternalError`, and both protocol eras are retained
  without a consumer migration. It moves ADR 0007's later Tasks adoption to the exact
  2.5.0 / 2.5.0 pair.
- [ADR 0007](decisions/0007-tasks-extension-compatibility.md) adopts the exact
  `ModelContextProtocol.Extensions.Tasks` / core pair for later opt-in runtime delivery (2.5.0 / 2.5.0
  since ADR 0054).
  It requires protocol 2026-07-28 plus per-request capability metadata, synchronous fallback, a
  host-owned allowlist, finite retention, process-lifetime handles, and secret-safe background
  failure handling. It does not promise that later extension and core releases remain in lockstep.
- Future SDK major upgrades must add or supersede an ADR before release. The record must include the
  exact package lineage, supported protocol eras, public-change classification, raw-wire evidence,
  and consumer migration for each breaking correction.

## Where To Bump The Version String

The repo has **seven** files that hold a literal `X.Y.Z` version string, plus `SECURITY.md`'s supported-versions Yes row (`X.Y.x`). All seven exact-pin files must move together on every release. `SECURITY.md` retargets only when `major.minor` changes (patch bumps leave it in place). The drift check is automated (see *Pre-merge verification command* below); every bump PR must keep the seven pins and the `SECURITY.md` Yes row in agreement or `verify-version-drift.ps1` will fail.

| # | File | Field | Consumer | Notes |
|---|------|-------|----------|-------|
| 1 | `Directory.Build.props` | `<Version>` element | MSBuild master | Flows to `AssemblyVersion`, `FileVersion`, and `InformationalVersion` (via SourceLink) for every project that inherits the props. This is what `server_info` returns at runtime and what the MCP `initialize` handshake reports as `serverInfo.version` — `Program.cs` reads it via reflection, so the host code itself is never edited for a version bump. |
| 2 | `.claude-plugin/plugin.json` | `"version"` | Claude Code plugin loader | Canonical for `/plugin update`. The Claude Code client uses this value to decide whether the cached install in `~/.claude/plugins/cache/.../<version>/` is stale. If you change code without bumping this, existing users will not see your changes (the install cache hash matches the recorded version). |
| 3 | `.claude-plugin/marketplace.json` | `plugins[].version` | Marketplace catalog entry | Discovery/listing. Per the [Claude Code plugins reference](https://code.claude.com/docs/en/plugins-reference#metadata-fields), if both `plugin.json` and the marketplace entry set `version`, `plugin.json` wins. Keep them aligned anyway — drift here surfaces in the `/plugin` discover UI. |
| 4 | `manifest.json` (repo root) | `"version"` | Legacy DXT-style manifest | Not read by Claude Code's plugin loader (which uses `.claude-plugin/plugin.json` per file #2). Kept for parity with other consumers / older tooling that still parses the DXT format. Bump it together with the others to avoid confusion. Sets `tools_generated` / `prompts_generated` because the live surface is far larger than a static list; authoritative counts come from `server_info` / `roslyn://server/catalog`. |
| 5 | `.claude-plugin/mcp.json` | `args[]` package token | Claude Code plugin launcher | Pins `dnx` to `Darylmcd.RoslynMcp@X.Y.Z`, keeping the plugin runtime aligned with its manifests. |
| 6 | `.claude-plugin/server.json` | Top-level `"version"` AND `packages[0].version` | MCP Registry manifest | The `io.github.sight-picture/roslyn-mcp` registry entry. Both fields must move together — the top-level `version` is the manifest version; `packages[0].version` is the published NuGet package version. The drift check enforces both. |
| 7 | `CHANGELOG.md` | `## [X.Y.Z] - YYYY-MM-DD` header | Release notes anchor | The new section header for the release line. Must be added (not edited) — historical entries stay in place. |
| 8 | `SECURITY.md` | Supported Versions Yes row `{major}.{minor}.x` | GitHub security policy | Derived from `Directory.Build.props`, not a second exact pin. Patch bumps leave this row unchanged; minor and major bumps must retarget it (and the `< X.Y` unsupported row). The drift check enforces the Yes row. C2 allows this file as an optional extra, not as one of the seven required exact-pin files. |

Locations that are **not** manual bumps (do not edit them):

- `src/RoslynMcp.Host.Stdio/Program.cs` — reads from the assembly attribute at runtime (`typeof(...).Assembly.GetName().Version`).
- `src/RoslynMcp.Host.Stdio/Tools/ServerTools.cs` — reads `AssemblyInformationalVersionAttribute` at runtime for `server_info`.
- `eng/update-claude-plugin.ps1` — reads version from `~/.claude/plugins/installed_plugins.json` at runtime (the `1.6.0` in the doc-comment example is illustrative only).
- `eng/verify-release.ps1` — invokes `verify-version-drift.ps1`; it is the authoritative release gate, not another version source.

### Pre-merge verification command

Run this from the repo root before merging a version-bump PR:

```bash
grep -n -H -E '"version"|<Version>|^## \[[0-9]|\| [0-9]+\.[0-9]+\.x' \
    Directory.Build.props \
    .claude-plugin/plugin.json \
    .claude-plugin/marketplace.json \
    .claude-plugin/mcp.json \
    .claude-plugin/server.json \
    manifest.json \
    CHANGELOG.md \
    SECURITY.md
```

The grep is intentionally inclusive. When eyeballing the output:

- **Must agree on the new version:** `Directory.Build.props:<line>`, `.claude-plugin/plugin.json:3`, `.claude-plugin/marketplace.json` plugin entry (the `plugins[].version` line, **not** line 9), `.claude-plugin/mcp.json` package pin, `.claude-plugin/server.json` (both the top-level `version` AND `packages[0].version`), `manifest.json:4`, the **top** `CHANGELOG.md` `## [X.Y.Z]` header, and `SECURITY.md`'s Supported Versions Yes row (`{major}.{minor}.x`).
- **Ignore:** `.claude-plugin/marketplace.json:9` is the marketplace catalog's own `metadata.version` schema version (`1.0.0`) — it does not track the plugin version. Older `## [X.Y.Z]` headers further down `CHANGELOG.md` are historical entries, not drift.

This drift check is automated: `eng/verify-version-drift.ps1` runs at the top of `eng/verify-release.ps1` and exits non-zero if any of the seven exact-pin files disagree or `SECURITY.md`'s Yes row is not `{major}.{minor}.x`. The manual grep is still useful for quick eyeballing but is no longer the only gate.

## Release Lag Guard

`eng/verify-changelog-fragments.ps1` also warns (never fails) when a current `changelog.d/*.md` fragment with `category: Fixed` has been unreleased longer than `CHANGELOG_FIXED_MAX_AGE_DAYS` days (default `7`; an invalid or non-positive value falls back to `7`). Age is the committer date of the commit that added the fragment, so squash and rebase merges count from merge time. The warning reads `changelog.d/<name>.md: Fixed fragment unreleased for N days (threshold T; ...). Cut a release.` and is also emitted as a `::warning::` annotation under GitHub Actions. The guard is skipped silently on shallow clones or when git history is unavailable.

## Release Checklist

1. Run `eng/verify-release.ps1`.
2. Review the generated publish hash manifest under `artifacts/manifests/`.
3. Review dependency audit output from CI.
4. Confirm `server_info` and `server_catalog` reflect the intended support tiers; for supported prior release pairs, use `roslyn://server/catalog-diff/{fromVersion}/{toVersion}` as a machine-readable review aid.
5. For material surface, preview/apply-behavior, or tiering changes, review the latest `*_mcp-server-surface-test.md` run in the repository-root `audit-reports/` directory.
6. **Run the version-string drift check** from [Where To Bump The Version String](#where-to-bump-the-version-string). All seven exact-pin files must agree, and `SECURITY.md` must list `{major}.{minor}.x`.
7. Publish. Bump the version in the seven files (and retarget `SECURITY.md` when `major.minor` changes; the maintainer `release-cut` flow wraps this), merge to `main`, then push the tag `vX.Y.Z`. The tag triggers the `publish-nuget` workflow, which verifies the tag matches the canonical version, runs `verify-release.ps1`, packs `Darylmcd.RoslynMcp`, pushes it to nuget.org through GitHub OIDC trusted publishing, and then publishes `.claude-plugin/server.json` to the MCP Registry. The expected outcome is a new package version on nuget.org and a matching registry entry. Run the workflow manually with `dry_run` to validate and pack without pushing, or with `publish_registry` to recover a registry publish. `eng/publish-nuget.ps1` is the local fallback; it needs `NUGET_API_KEY` and supports `-NoPush`. Afterwards refresh both local install layers per [reinstall.md](reinstall.md).
8. Confirm docs remain synchronized (`README.md`, `AGENTS.md`, and `docs/product-contract.md`) for any surface or tiering change.

## Agent Session Release Gate

Session-complete rules for release-impacting work live in [`AGENTS.md`](../AGENTS.md) (Standing Engineering Directives, including verify-before-done).

## CI Gate

CI runs on pull requests, merge-queue groups, manual dispatch, and the weekly schedule. Push-to-`main` is intentionally
omitted because protected-branch changes arrive through a validated PR; see `CI_POLICY.md` for the
canonical trigger and runner contract.

- restore
- build
- test
- publish host executable
- upload publish artifacts and hash manifest
- run `pwsh -NoProfile -File ./eng/verify-nuget-audit.ps1` (fail-closed restore audit for top-level and transitive advisories)
