---
category: Maintenance
---

- **Maintenance:** Updated the MCP C# SDK (`ModelContextProtocol`) from 2.4.1 to 2.5.0 after a dedicated servicing review (ADR 0054). Well-formed requests behave the same on both supported protocol eras (2025-11-25 and 2026-07-28), and no client migration is needed. A malformed request carrying an unpaired UTF-16 surrogate escape in `requestState`, or in 2026-07-28 request metadata, is now refused with `InvalidParams` (-32602) instead of `InternalError` (-32603). The SDK's new dependency floors move the shipped `Microsoft.Extensions.AI.Abstractions` to 11.1.0.
