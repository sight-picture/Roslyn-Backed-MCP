# verify-release-test-run-no-blame-hang — Leave evidence when a hosted test leg is cancelled at the job timeout

**row:** `verify-release-test-run-no-blame-hang` · **pri:** `Low` · **size:** `M` · **verified:** `a3bd3a9b09dff3e618c4f0b7feebd2faa36722d4`

## Anchors

- `eng/verify-release.ps1:704-722`
- `.github/workflows/ci.yml:108`

## Acceptance

- [ ] A test that hangs on a hosted leg produces a test name and dump/sequence file before the job `timeout-minutes` cancels the leg, and the artifacts are uploaded.

## Evidence

- Run 51345829091 job 158628870050 (PR 2410 head `ad8c3c4b`, `windows-hosted-1-of-6`) was cancelled at 45 min with no TRX, dump or test name. Diagnosed as a slow runner (inference, not proof). P2, reach L2, origin pre-existing (I5).
