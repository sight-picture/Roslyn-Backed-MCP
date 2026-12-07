---
category: Maintenance
---

- **Maintenance:** Cancel and join test-held MRTR, auto-load, and elicitation calls before their transports are disposed. Closes `workspace-mrtr-wire-test-timeout-ownership`, and `mcp-sdk-client-cancellation-notification-unobserved`, which the ModelContextProtocol 2.4.1 bump fixed (the 2.3.0 client dropped `notifications/cancelled`).
