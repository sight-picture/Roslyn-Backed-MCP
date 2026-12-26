---
category: Fixed
---

- **Fixed:** Docker runtime stage now uses `sdk:11.0` to match `global.json` and the build stage, so net11 workspaces can restore and build in the container. Closes `docker-runtime-sdk-11`.
