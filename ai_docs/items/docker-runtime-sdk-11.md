# docker-runtime-sdk-11 — Move the container's runtime stage to the .NET 11 SDK

**row:** `docker-runtime-sdk-11` · **pri:** `Medium` · **size:** `S` · **verified:** `06f573278f595bad894c1b205b42df806fd3748e` · **deps:** `net10-host-msbuild-locator-sdk-11-workspaces`

## Anchors

- `Dockerfile:16` — `FROM mcr.microsoft.com/dotnet/sdk:10.0 AS runtime`.
- `tests/RoslynMcp.Tests/DockerBuildContractTests.cs:17-19` — pins the build stage image to global.json's SDK major.minor.

## Acceptance

- [ ] The runtime stage uses the SDK image matching global.json's major.minor (today 11.0), so net11.0 and SDK-11-pinned workspaces restore and build inside the container.
- [ ] `DockerBuildContractTests` pins the runtime-stage image the same way it pins the build stage.
- [ ] The container image starts the server (it relies on `RollForward=LatestMajor`; the sdk:11.0 image has no .NET 10 runtime).

## Evidence

- Runtime stage `sdk:10.0` has no SDK 11, so net11.0 workspaces fail restore/build in the container (NETSDK1045); found by cold plan review of row `net10-host-msbuild-locator-sdk-11-workspaces` 2026-12-09.
- Depends on that row's B-P1 (host `RollForward=LatestMajor`).
- Impact P2; reach L2 (container users loading net11 workspaces); origin pre-existing.
