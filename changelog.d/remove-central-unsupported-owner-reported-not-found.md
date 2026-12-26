---
category: Fixed
---

- **Fixed:** `remove_central_package_version_preview` now says why it cannot remove a declared central package version (in `guidanceMessage`, with an empty `previewToken`) instead of answering "not found" or failing with "not enabled" or a missing `Directory.Packages.props`: a property or list value, a repeated declaration, several declaring files, or a file it may not edit. A wildcard `Include` declares no package version and is still "not found". (`remove-central-unsupported-owner-reported-not-found`)
