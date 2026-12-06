---
category: Fixed
---

- **Fixed:** Unknown `tools/call` names now return JSON-RPC `InvalidParams` (`-32602`) instead of an `isError` `InternalError` tool result. Closes `unknown-tool-jsonrpc-32602`.