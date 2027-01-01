---
category: Fixed
---

- **Fixed:** An undo that lowers the workspace version now revokes every solution preview token held for the workspace, whether it was previewed before or after the undone apply: redeeming one answers with the existing stale-token refusal (`Success:false`), and `workspace_fork_apply` answers with its stale-token error. Previously a preview taken after the undone apply could write the undone content back. The revocation is conservative, so some refused tokens previewed before the apply might still have applied correctly; run the preview again. Build, test run, vulnerability scan and validation also report a workspace change (and do not cache the scan) when an undo and another apply during the run return the version to the number the run started at.
