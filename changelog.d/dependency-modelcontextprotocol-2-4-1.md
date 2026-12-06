---
category: Maintenance
---

- **Maintenance:** Updated the MCP C# SDK (`ModelContextProtocol`) from 2.3.0 to 2.4.1 after a dedicated servicing review (ADR 0051). Advertised output schemas and structured results are unchanged on both supported protocol eras (2025-11-25 and 2026-07-28), and no client migration is needed. Structured tools must now advertise object-rooted output schemas, which every shipped tool already does, because the SDK passes a tool's own result through unchanged and SDK 2.4's advertised schema for a non-object tool on pre-2026-07-28 clients admits no `{ result: ... }` wrap; the former server-side wrap, which no shipped tool reached, is removed. Third-party notices, the upgrade matrix and the ADR 0007 Tasks version pair move to 2.4.1.
