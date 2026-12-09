---
category: Maintenance
---

- **Maintenance:** The test suite's .NET 8 reference-pack download now lives in a restore-only `netstandard2.0` project, so restore no longer fails with NU1505 (duplicate `Microsoft.NETCore.App.Ref` download) on SDK roots that lack the net10 targeting pack, such as the SDK-floor CI job after .NET SDK 10.0.405.
