---
category: Fixed
---

- **Fixed:** `move_type_to_project_preview` no longer offers a move whose result does not compile because the moved type uses a type left in the source project. It adds the project reference the destination needs, choosing the framework-compatible build of a multi-targeted project, and drops literal `<Compile Include>` items for a source file the move deletes. It refuses when the reference would be circular or no framework is compatible, when the destination can reach the source type but already binds its name to a different one, or when the result would have new compiler errors. An internal source type the destination cannot reach does not cause a refusal where the destination declares its own type of that name; the moved code then uses that declaration. Workspace status now lists only `TargetFramework` for a project that sets it alongside `TargetFrameworks`, matching what MSBuild builds.
