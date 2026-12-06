# composite-token-cross-host-closeout — Close the portable composite token contract

**row:** `composite-token-cross-host-closeout` · **pri:** `Medium` · **size:** `S`

## Anchors

- `tests/RoslynMcp.Tests/Helpers/ProductionParityMcpHarness.cs`
- `docs/release-policy.md`
- `ai_docs/runtime.md`
- `ai_docs/references/environment-variables.md`
- `docs/decisions/0005-stable-profile-preview-apply-closure.md:49-50` (Consumer migration: no token transfer across server restarts)

## Acceptance

- [ ] `tools/call apply_composite` through two MCP harnesses succeeds cross-host.
- [ ] Docs state persisted-token portability (`docs/release-policy.md` composite-token bullet, `environment-variables.md` `ROSLYNMCP_PREVIEW_PERSIST_DIR`, and an amendment note to ADR 0005 Consumer migration excepting persisted composite tokens); the held lifecycle boundary is re-vetted on the new base.

## Evidence

- `docs/release-policy.md:22` composite-token bullet (rewritten in PR #2290) states current disk-persisted behavior and says cross-process redemption awaits this row; `ai_docs/references/environment-variables.md` `ROSLYNMCP_PREVIEW_PERSIST_DIR` says the same.
