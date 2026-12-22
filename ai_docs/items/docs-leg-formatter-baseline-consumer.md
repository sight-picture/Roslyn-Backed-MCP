# docs-leg-formatter-baseline-consumer — Stop running the formatter baseline tests on docs-only PRs

**row:** `docs-leg-formatter-baseline-consumer` · **pri:** `Medium` · **size:** `S` · **verified:** `a87d404fa482dadc7f9c35f33e64767fd74906cd`

## Anchors

- `eng/docs-tier-test-consumers.json`
- `tests/RoslynMcp.Tests/FormatterBaselineContractTests.cs`
- `ai_docs/runtime.md`

## Acceptance

- [ ] `RoslynMcp.Tests.FormatterBaselineContractTests` is under `nonConsumers` with a reason, not under `consumers`.
- [ ] `DocsTierTestConsumerContractTests` passes.
- [ ] The docs-route duration quoted in `ai_docs/runtime.md` matches a measured run.

## Evidence

- Docs-leg run 50643146409: 223 s of a 226 s test phase was this class; the job took 433 s (30-run median).
- Its real-repository test runs `dotnet format RoslynMcp.slnx` twice. Every input is code tier (`eng/resolve-ci-topology.ps1` `$sourceRootMarkdownPattern`; `.editorconfig`, `eng/**`).
- Cold review 2026-12-21: no docs- or evidence-tier defect class loses its catcher.
- Residual: a docs PR would no longer incidentally expose SDK or formatter environment drift; the next code PR or scheduled run does.
- Estimated saving: about 140 s per docs-only PR (not measured).
