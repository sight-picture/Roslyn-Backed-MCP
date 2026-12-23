# test-discovery-project-failure-silently-partial — Surface per-project discovery failures in test_discover results

**row:** `test-discovery-project-failure-silently-partial` · **pri:** `Medium` · **size:** `M`

## Anchors

- `src/RoslynMcp.Roslyn/Services/TestDiscoveryService.cs`

## Acceptance

- [ ] A project whose discovery throws (non-cancellation) is logged with the exception and reported through an existing payload-safe diagnostics channel; remaining projects still return; cancellation propagates; deterministic test with an injected failure.

## Evidence

- TestDiscoveryService.cs ~:79-82 logs and skips a failing project; same observability defect class as PR 2052 (sweep failures).

## Notes

2026-12-15: resized S -> M; the fix spans five production files. Open operator decision before work: whether a new field on the test_discover result counts as additive (minor) or breaking (major).

2026-12-23 (base 9d94d461), operator ruling needed. Attempt: planned from source and release-policy reading; nothing built. Done on main: per-project catch logs, others continue, partial not cached, validate_* not clean. Missing: caller-visible skip (TestDiscoveryDto has only [JsonIgnore] HasSkippedProjects) on test_discover, test_related, test_related_files and prompt review_test_coverage. docs/release-policy.md allows additive status fields in a minor, but ADR 0041 treats a new success shape as major (example: partial) and ADR 0043 lists new published text as major. Option A (recommended): dated exception, ship in 5.x as Added: optional skippedProjects string[] on test_discover (key omitted when nothing skipped), one count-only missReasons entry on the related tools, ADR 0055 plus release-policy line. Option B: hold for major; test_discover stays silently partial. Consistent with the 2026-12-15 note: size M, 4 production files.

Operator 2026-12-23: no major releases yet; skip work that would trigger a major in this repo. No 5.x exception was granted.
