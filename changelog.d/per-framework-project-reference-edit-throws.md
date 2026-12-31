---
category: Fixed
---

- **Fixed:** Applying a preview that edits a project reference no longer fails when the project declares that reference once per target framework, or spells its `Include` path in a non-canonical way (for example `../App/../Lib/Lib.csproj`). The edit is applied and the project file holds the planned item changes.
