---
category: Changed
---

- **Changed:** The server, and the `evaluate_csharp` script worker it launches, now run on the newest installed GA .NET runtime (10 or later) instead of only on .NET 10, so the server also starts on a machine with only .NET 11 installed. Scripts see that runtime's behavior and `Environment.Version`. Opt out with `DOTNET_ROLL_FORWARD=Minor`. Part of `net10-host-msbuild-locator-sdk-11-workspaces`.
