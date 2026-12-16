# actionlint-api-fallback-unauthenticated — Authenticate the actionlint release-asset API fallback

**row:** `actionlint-api-fallback-unauthenticated` · **pri:** `Medium` · **size:** `S` · **verified:** `46abcd8712e1ae19ad417fddd7c88e0e984463e6`

## Anchors

- `eng/verify-actionlint.ps1:282` — `Invoke-WebRequest` on the GitHub asset API sends only `Accept`; no token.
- `.github/workflows/ci.yml` — the step that runs release verification; the script needs a token in its environment there.

## Acceptance

- [ ] When a token is available, the API fallback authenticates; without one it behaves as today. The token is never printed and is not sent to the redirect target.
- [ ] The workflow step that runs the script provides the token with no permission broader than it already has.
- [ ] A test shows the header is sent with a token and absent without one, and is seen failing on the current code.

## Evidence

- Hosted run 48424355255: the fallback failed with 403 "rate limit exceeded".
- P2, reach L1, origin pre-existing.
- PR #2325 (closed unmerged 2026-12-14, no comment) attempted a fix it described as unverified, including whether the header survives the API redirect. Branch `origin/claude/relaxed-albattani-00ov56` (7dd29f50) holds that patch; treat it as a starting point only.
- `verify-actionlint-per-worktree-download` (Low) covers caching and does not fix a fresh hosted runner.
