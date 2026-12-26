# organize-usings-unrestored-imports — Preserve required imports in incomplete compilations

**row:** `organize-usings-unrestored-imports` · **pri:** `Medium` · **size:** `M`

## Anchors

- `src/RoslynMcp.Roslyn/Services/RefactoringService.cs:546` — PreviewOrganizeUsingsAsync selects CS8019 and stores a preview without checking reference completeness.
- `src/RoslynMcp.Host.Stdio/Tools/RefactoringTools.cs:65` — public organize_usings_preview contract describes unused-import removal; bootstrap requires workspace_load.
- `tests/RoslynMcp.Tests/RefactoringToolsIntegrationTests.cs:31` — extend existing organize-usings coverage.

## Acceptance

- [ ] Prevent organize_usings_preview from offering required package-import deletions when project references/restore assets are unavailable. Enforce a compatible readiness prerequisite or preserve imports whose unused status cannot be established; do not merely label an unsafe deletion safe.
- [ ] Observe an existing-fixture regression red on the old service using a loaded project with missing restore references and required package imports, then green after the fix. Keep the complete/restored case preserving required imports and removing genuinely unused imports.
- [ ] Preserve current source/trivia and documented restored-workspace behavior. Assess any stable refusal/response change under release-policy contract care before implementation; add ADR/migration evidence when required.

## Evidence

- Observed2026-12-26 on installed5.5.1+d849eb1f71e8fc58c0305b415116156c1db3767e, runtime.NET11.0.1.
- Loaded consumer workspace reported isLoaded:true, isReady:false, restoreRequired:true, zero workspace errors. organize_usings_preview returned a redeemable preview token and proposed deleting using NUnit.Framework, using NSubstitute, and using log4net.Appender; warnings, guidanceMessage and callsiteUpdates were null.
- The consumer source already used NUnit test/constraint/assertion types and NSubstitute.Substitute. No global/project imports supplied them. After the admitted restore/build, ready preview retained the package imports and independent symbol_info bound NUnit and NSubstitute types. Consumer baseline/final scoped179-case suites passed. No unsafe preview was applied.
- Raw unrestored status/arguments/result are retained by the maintainer; original ready-loader output is a transcript observation, explicitly not mislabeled as a saved raw response. Additional raw ready preview and independent symbol checks corroborate the binding. Private consumer paths and code are intentionally omitted from this public item.
- Owning method inspected at installedd849 and current main6b198165: the organize method is unchanged. It trusts CS8019 from the current compilation and returns null warnings. The public tool metadata declares loaded-workspace bootstrap without an organize-specific restore prerequisite.
- Trigger→harm: semantic cleanup on an incomplete project silently proposes removing imports required by the restored source, misleading the caller into a future compile break. ReachL1; originpre-existing; impactP2; routeI5. The observed defect is preview correctness; no apply or post-apply failure is claimed.

## Reproduction shape

Use a minimal consumer with explicit NUnit/NSubstitute package references and no global/project imports for them. Source should use Test/Assert and Substitute with ordinary namespace imports. Load with autoRestore:false while project.assets.json is absent, capture status, then preview organize-usings. Compare the unchanged source after a sanctioned restore/build/reload. This public minimal reproducer is a proposed regression shape, not a separately executed reproduction claim.

## Context

File under the server owning the behavior; consumer work retained necessary imports and used restored semantic evidence. Continue using functioning navigation/verification tools. No server implementation change, diagnostic suppression, forced apply, machine update or consumer workaround code was introduced. Parenthesized version data describe the observed server, not a dependency upgrade recommendation.
