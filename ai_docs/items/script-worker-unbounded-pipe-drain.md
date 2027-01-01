# script-worker-unbounded-pipe-drain — Bound the post-exit drain of script worker pipes

**row:** `script-worker-unbounded-pipe-drain` · **pri:** `Medium` · **size:** `S` · **verified:** `777d1e1ac961e34c575fab55694386126ee4aec0`

## Anchors

- `src/RoslynMcp.Roslyn/Services/ScriptWorkerProcess.cs:222-223`

## Acceptance

- [ ] A script that leaves a child holding stdout/stderr returns within the hard deadline; regression test red on old code.

## Evidence

- Finding: P2, reach L2, origin pre-existing, I5. Trigger -> harm: evaluate_csharp script starts a child by reflection, and the call hangs.
- Source trace plus a pipe probe; not reproduced through the server.
