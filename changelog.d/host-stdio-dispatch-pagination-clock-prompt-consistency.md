---
category: Changed
---

- **Changed:** Host.Stdio pagination refusals for `test_discover`, `test_run`, and `symbol_search` now use the shared `ParameterValidation.ValidatePagination` text; `get_prompt_text` accepts numeric strings for integer prompt arguments, matching `prompts/get`. Direct-write dispatch is named `WriteByWorkspaceIdAsync`.
