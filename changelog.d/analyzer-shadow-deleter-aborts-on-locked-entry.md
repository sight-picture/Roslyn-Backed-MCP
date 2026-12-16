---
category: Fixed
---

- **Fixed:** Cleanup of server-owned directories (analyzer shadow copies and validation forks) no longer stops at the first locked entry. Every other entry is deleted, the failure names the locked ones, and a partly deleted fork stays recognized so a later expiry sweep can finish it. Closes `analyzer-shadow-deleter-aborts-on-locked-entry`.
