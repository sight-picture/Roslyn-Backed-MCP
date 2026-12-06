# C7 — MCP best practice (BPA)

Era: **modern**. Rubric: `spec_revision=2026-07-28`, gate **fresh** (57 rules).

| id | pass/fail/n-a/blocked | evidence |
|---|---|---|
| BP-P-01 | pass | ai_docs/audits/20261205-1647/raw/001_discover.json |
| BP-P-02 | pass | ai_docs/audits/20261205-1647/raw/002_bad_protocol_version.json |
| BP-P-03 | pass | ai_docs/audits/20261205-1647/raw/003_tools_list_no_meta.json |
| BP-P-04 | pass | ai_docs/audits/20261205-1647/raw/004_tools_list.json |
| BP-P-05 | blocked | server-unavailable — second-process list diff not run this harness session |
| BP-P-06 | pass | ai_docs/audits/20261205-1647/raw/004_tools_list.json |
| BP-P-07 | pass | ai_docs/audits/20261205-1647/raw/004_tools_list.json |
| BP-P-08 | pass | ai_docs/audits/20261205-1647/raw/001_discover.json |
| BP-P-09 | pass | ai_docs/audits/20261205-1647/raw/002_bad_protocol_version.json |
| BP-P-13 | pass | docs/decisions/0003-sdk-2x-wire-compatibility.md |
| BP-P-10 | n-a | n/a when no path needs a client capability |
| BP-P-11 | pass | ai_docs/audits/20261205-1647/raw/001_discover.json |
| BP-P-12 | pass | ai_docs/audits/20261205-1647/raw/010_initialize_legacy.json |
| BP-L-01 | n-a | era: modern-only server |
| BP-T-01 | pass | ai_docs/audits/20261205-1647/raw/004_tools_list.json |
| BP-T-02 | blocked | server-unavailable — multi-call order diff not run |
| BP-T-03 | pass | tests/RoslynMcp.Tests/ServerDiscoveryWireTests.cs |
| BP-T-04 | pass | ai_docs/audits/20261205-1647/raw/004_tools_list.json |
| BP-T-05 | pass | tests/RoslynMcp.Tests/StructuredContentWireContractTests.cs |
| BP-T-06 | pass | ai_docs/audits/20261205-1647/raw/009_workspace_load_missing_path.json |
| BP-T-07 | fail | ai_docs/audits/20261205-1647/raw/008_unknown_tool.json |
| BP-T-08 | pass | ai_docs/audits/20261205-1647/raw/009_workspace_load_missing_path.json |
| BP-T-09 | n-a | n/a when single-user local stdio |
| BP-T-10 | n-a | n/a when no `x-mcp-header` is used |
| BP-T-11 | pass | src/RoslynMcp.Host.Stdio/Tools/ToolDispatch.cs |
| BP-T-12 | blocked | server-unavailable — listChanged stream probe not run |
| BP-T-13 | n-a | n/a when no list paginates |
| BP-T-14 | n-a | n/a when the server never emits progress |
| BP-T-15 | blocked | sdk-unsupported — modern client cancellation notification not observable per ai_docs/items/mcp-sdk-client-cancellation-notification-unobserved.md |
| BP-T-16 | blocked | sdk-unsupported — same SDK cancel notification gap |
| BP-T-17 | pass | ai_docs/audits/20261205-1647/raw/011_stdout_line_audit.json |
| BP-A-01 | pass | ai_docs/audits/20261205-1647/raw/001_discover.json |
| BP-A-02 | pass | ai_docs/audits/20261205-1647/raw/004_tools_list.json |
| BP-A-03 | pass | ai_docs/audits/20261205-1647/raw/009_workspace_load_missing_path.json |
| BP-A-04 | blocked | server-unavailable — full-size response sizing not run |
| BP-A-05 | pass | ai_docs/audits/20261205-1647/raw/009_workspace_load_missing_path.json |
| BP-A-06 | pass | ai_docs/audits/20261205-1647/raw/004_tools_list.json |
| BP-A-07 | pass | docs/product-contract.md |
| BP-A-08 | pass | ai_docs/audits/20261205-1647/raw/001_discover.json |
| BP-S-01 | n-a | n/a when stdio without auth |
| BP-S-02 | n-a | n/a unless the server proxies a third-party oauth api |
| BP-S-03 | n-a | n/a when there are no handles |
| BP-S-04 | pass | docs/product-contract.md |
| BP-S-05 | n-a | n/a when there is no oauth |
| BP-S-06 | n-a | n/a when the server never validates caller-supplied schemas |
| BP-S-07 | pass | tests/RoslynMcp.Tests/RootBoundaryErrorWireTests.cs |
| BP-S-08 | pass | ai_docs/audits/20261205-1647/raw/harness_stderr.log |
| BP-X-01 | pass | ai_docs/audits/20261205-1647/raw/011_stdout_line_audit.json |
| BP-X-02 | pass | ai_docs/audits/20261205-1647/raw/011_stdout_line_audit.json |
| BP-X-03 | blocked | server-unavailable — stdin EOF timing not run |
| BP-X-04 | n-a | n/a when stdio-only |
| BP-X-05 | n-a | n/a when stdio-only |
| BP-D-01 | pass | ai_docs/audits/20261205-1647/raw/001_discover.json |
| BP-D-02 | pass | ai_docs/audits/20261205-1647/raw/001_discover.json |
| BP-R-01 | blocked | server-unavailable — missing resource URI probe not captured |
| BP-M-01 | pass | manifest.json |
| BP-M-02 | fail | manifest.json |