# 05 — C4 Schemas

`004_tools_list.json`: 171 `inputSchema` objects; required fields present on probed tools (`workspace_load.path`). Unknown-tool and missing-required paths produce structured errors (`008_*`, `009_*`).

Annotations: preview tools carry `readOnlyHint` / `destructiveHint` per SDK projection (spot-checked in list capture).

Output schema conformance: covered by `StructuredContentWireContractTests` (30 passed).