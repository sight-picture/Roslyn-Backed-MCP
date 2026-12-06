# 07 — C6 Parity

| Check | Result |
|---|---|
| Registered vs list | 171 tools — harness + `server_info` agree |
| Doc count claims | README / `src/RoslynMcp.Host.Stdio/README.md`: **171 / 110 / 61** — matches live |
| Skills count | `docs/setup.md` / README: **32 shipped skills** — matches glob |
| Over-promising | No sampled tool description claims capabilities absent from schema |
| Backend version | Roslyn 5.12 / .NET 10 aligned with `server_info` |

**Pin drift:** Cursor-registered server commit `cacf6ec…` ≠ audit target HEAD `bc9b64f…` — session calls may not match checkout harness behavior.