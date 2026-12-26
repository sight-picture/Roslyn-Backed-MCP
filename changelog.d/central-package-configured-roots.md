---
category: Fixed
---

- **Fixed:** the central package tools and `add_package_reference_preview` now apply the configured-root check to every `Directory.Packages.props` read, and the search for package consumers no longer leaves the configured roots through a directory or file link. MSBuild evaluation still imports files wherever the build imports them. A skipped path is reported in `warnings` or `guidanceMessage` by the stable tools, and a preview that depended on an outside file now returns an empty `previewToken`; the experimental `add_central_package_version_preview` and `migrate_package_preview` may refuse instead. To keep the earlier result, add the file's directory to `ROSLYNMCP_SANCTIONED_ROOTS`. See `docs/decisions/0055-central-package-reads-follow-configured-roots.md`. (`central-package-configured-roots`)
