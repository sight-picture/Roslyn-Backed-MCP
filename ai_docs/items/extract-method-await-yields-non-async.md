# extract-method-await-yields-non-async — Emit an async method when the extracted region awaits

**row:** `extract-method-await-yields-non-async` · **pri:** `High` · **size:** `S` · **verified:** `a88637a741c049878d436f88b9354e302288c160`

## Anchors

- `src/RoslynMcp.Roslyn/Services/ExtractMethodService.cs:322-400` — method and call-site construction handle static but not async.

## Acceptance

- [ ] Extracting statements that contain `await` yields either a compiling async method with an awaited call, or a specific refusal.
- [ ] A regression test compiles the result and is seen failing on the current code.

## Evidence

- Source reading on main @9a741cc3, no runtime probe: no `async`/`await` handling in the file.
- P1, reach L1, origin pre-existing.
