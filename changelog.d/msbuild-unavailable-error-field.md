---
category: Added
---

- **Added:** `workspace_load` now returns an optional `msbuildUnavailable {runtimeVersion, remediation}` error field when the .NET installation running the server has a runtime but no .NET SDK the server can load MSBuild from; the error category, message and exception type are unchanged. Closes `msbuild-unavailable-error-field`.
