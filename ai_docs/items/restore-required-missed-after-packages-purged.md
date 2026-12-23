# restore-required-missed-after-packages-purged — Flag restore when restored packages are gone

**row:** `restore-required-missed-after-packages-purged` · **pri:** `Medium` · **size:** `S` · **verified:** `9d94d4619ccf0bc6580748b80af60e50d7411298`

## Anchors

- `src/RoslynMcp.Roslyn/Services/RestoreStalenessDetector.cs:229`
- `tests/RoslynMcp.Tests/RestoreStalenessDetectorTests.cs`

## Acceptance

- [ ] A project restored and then stripped of its packages folder reports `restoreRequired=true` with a restore hint.
- [ ] Red-first test.

## Evidence

- Planner probe on a local Debug build (remediation 2026-12-23): packages folder deleted after restore gave `restoreRequired=false`, no hint. P2, reach L2, origin pre-existing (I5).
