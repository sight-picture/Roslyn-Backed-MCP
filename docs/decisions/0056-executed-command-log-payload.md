# ADR 0056 — `LogCommandExecuted` carries only the exit code

- **Status:** Accepted (2026-12-28)
- **Deciders:** repository maintainers
- **Scope:** the event 3001 log record written for every gated `dotnet` command
- **Supersedes:** nothing
- **Refines:** ADR 0041 Rule 2
- **Superseded by:** nothing

## Context

Event 3001 (`LogCommandExecuted`) logged the target path and the joined `dotnet` argument list, including the caller's `test_run` filter, in both the rendered message and the `targetPath` and `arguments` fields of the JSON-lines log. The log file is the default sink. The request and response of the tools that run these commands are unaffected.

## Decision

- Drop `targetPath` and `arguments` from event 3001. The message is `Executed dotnet command (ExitCode={ExitCode})`.
- Event id, event name, level and `exitCode` are unchanged.
- Release class: minor, `Fixed`, under ADR 0041 Rule 2 (caller filter text and paths removed from a documented log event).
- Rejected: retiring event 3001 (major).

## Migration

| Before | After |
|---|---|
| `fields.targetPath`, `fields.arguments` | Removed |
| Message text with path and arguments | `Executed dotnet command (ExitCode=N)`; branch on `eventId` or `eventName`, not on message text |
| Verb and target kind parsed from `arguments` | `CommandGateCompleted` with the same `correlationId` (`verb`, `targetKind`) |
| Filter text read from the log | Keep the request's `filter` on the client |

## Consequences

- No tool request or response changes.
- A log no longer identifies which project a command ran against; `targetKind` is what remains.

## Wire evidence

Raw stdio capture of `workspace_load` then `test_run` with a sentinel filter on a generated package-free test project, base commit `b815dd9b` against the change. `<fixture>` and `<temp>` replace local directories; `<workspace-id>`, `<correlation-id>`, `<run-id>` and `<ts>` replace per-run values.

### `2025-11-25`, base

Request:

```json
{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"test_run","arguments":{"workspaceId":"<workspace-id>","filter":"FullyQualifiedName~SENTINEL-log-filter"}}}
```

Response:

```json
{"result":{"content":[{"type":"text","text":"{\r\n  \u0022execution\u0022: {\r\n    \u0022command\u0022: \u0022dotnet\u0022,\r\n    \u0022arguments\u0022: [\r\n      \u0022test\u0022,\r\n      \u0022Probe.csproj\u0022,\r\n      \u0022--nologo\u0022,\r\n      \u0022--logger\u0022,\r\n      \u0022trx\u0022,\r\n      \u0022--results-directory\u0022,\r\n      \u0022\\u003Cresults-directory\\u003E\u0022,\r\n      \u0022--filter\u0022,\r\n      \u0022\\u003Credacted\\u003E\u0022\r\n    ],\r\n    \u0022workingDirectory\u0022: \u0022.\u0022,\r\n    \u0022targetPath\u0022: \u0022Probe.csproj\u0022,\r\n    \u0022exitCode\u0022: 1,\r\n    \u0022succeeded\u0022: false,\r\n    \u0022durationMs\u0022: 2769,\r\n    \u0022stdOut\u0022: \u0022  Determining projects to restore...\\r\\n  Restored Probe.csproj (in 51 ms).\\r\\n  Probe -\\u003E bin/Debug/net10.0/Probe.dll\\r\\nTest run for bin/Debug/net10.0/Probe.dll (.NETCoreApp,Version=v10.0)\\r\\nA total of 1 test files matched the specified pattern.\\r\\nResults File: \\u003Cexternal-path\\u003E\\r\\n\\r\\n\u0022,\r\n    \u0022stdErr\u0022: \u0022Could not find testhost for test source \\u0027bin/Debug/net10.0/Probe.dll\\u0027.\\r\\n\\r\\nVerify that:\\r\\n  - The test project references the \\u0027Microsoft.NET.Test.Sdk\\u0027 NuGet package.\\r\\n  - The project has been built and the output is in \\u0027bin/Debug/net10.0\\u0027.\\r\\n  - The project\\u0027s target framework matches the installed .NET runtime.\\r\\n\\r\\nTest Run Aborted.\\r\\n\u0022,\r\n    \u0022earlyKillReason\u0022: null\r\n  },\r\n  \u0022total\u0022: 0,\r\n  \u0022passed\u0022: 0,\r\n  \u0022failed\u0022: 0,\r\n  \u0022skipped\u0022: 0,\r\n  \u0022failures\u0022: [],\r\n  \u0022failuresOffset\u0022: 0,\r\n  \u0022failuresLimit\u0022: 25,\r\n  \u0022failuresTotal\u0022: 0,\r\n  \u0022hasMoreFailures\u0022: false,\r\n  \u0022failureEnvelope\u0022: {\r\n    \u0022errorKind\u0022: \u0022Unknown\u0022,\r\n    \u0022isRetryable\u0022: false,\r\n    \u0022summary\u0022: \u0022dotnet test exited with code 1 and produced TRX output despite the failed process. Inspect StdOutTail/StdErrTail for diagnosis.\u0022,\r\n    \u0022stdOutTail\u0022: \u0022  Determining projects to restore...\\r\\n  Restored Probe.csproj (in 51 ms).\\r\\n  Probe -\\u003E bin/Debug/net10.0/Probe.dll\\r\\nTest run for bin/Debug/net10.0/Probe.dll (.NETCoreApp,Version=v10.0)\\r\\nA total of 1 test files matched the specified pattern.\\r\\nResults File: \\u003Cexternal-path\\u003E\\r\\n\\r\\n\u0022,\r\n    \u0022stdErrTail\u0022: \u0022Could not find testhost for test source \\u0027bin/Debug/net10.0/Probe.dll\\u0027.\\r\\n\\r\\nVerify that:\\r\\n  - The test project references the \\u0027Microsoft.NET.Test.Sdk\\u0027 NuGet package.\\r\\n  - The project has been built and the output is in \\u0027bin/Debug/net10.0\\u0027.\\r\\n  - The project\\u0027s target framework matches the installed .NET runtime.\\r\\n\\r\\nTest Run Aborted.\\r\\n\u0022\r\n  },\r\n  \u0022commandDurationMs\u0022: 2801,\r\n  \u0022_meta\u0022: {\r\n    \u0022gateMode\u0022: \u0022rw-lock\u0022,\r\n    \u0022queuedMs\u0022: 5,\r\n    \u0022heldMs\u0022: 5,\r\n    \u0022elapsedMs\u0022: 2844\r\n  }\r\n}"}]},"id":3,"jsonrpc":"2.0"}
```

Event 3001 record:

```json
{"ts":"<ts>","level":"Information","category":"RoslynMcp.Roslyn.Services.GatedCommandExecutor","eventId":3001,"message":"Executed dotnet command for <fixture>\\Probe.csproj: test <fixture>\\Probe.csproj --nologo --logger trx --results-directory <temp>\\RoslynMcpTestResults\\<run-id> --filter FullyQualifiedName~SENTINEL-log-filter (ExitCode=1)","correlationId":"<correlation-id>","eventName":"LogCommandExecuted","fields":{"targetPath":"<fixture>\\Probe.csproj","arguments":"test <fixture>\\Probe.csproj --nologo --logger trx --results-directory <temp>\\RoslynMcpTestResults\\<run-id> --filter FullyQualifiedName~SENTINEL-log-filter","exitCode":1}}
```

### `2025-11-25`, change

Request:

```json
{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"test_run","arguments":{"workspaceId":"<workspace-id>","filter":"FullyQualifiedName~SENTINEL-log-filter"}}}
```

Response:

```json
{"result":{"content":[{"type":"text","text":"{\r\n  \u0022execution\u0022: {\r\n    \u0022command\u0022: \u0022dotnet\u0022,\r\n    \u0022arguments\u0022: [\r\n      \u0022test\u0022,\r\n      \u0022Probe.csproj\u0022,\r\n      \u0022--nologo\u0022,\r\n      \u0022--logger\u0022,\r\n      \u0022trx\u0022,\r\n      \u0022--results-directory\u0022,\r\n      \u0022\\u003Cresults-directory\\u003E\u0022,\r\n      \u0022--filter\u0022,\r\n      \u0022\\u003Credacted\\u003E\u0022\r\n    ],\r\n    \u0022workingDirectory\u0022: \u0022.\u0022,\r\n    \u0022targetPath\u0022: \u0022Probe.csproj\u0022,\r\n    \u0022exitCode\u0022: 1,\r\n    \u0022succeeded\u0022: false,\r\n    \u0022durationMs\u0022: 2248,\r\n    \u0022stdOut\u0022: \u0022  Determining projects to restore...\\r\\n  Restored Probe.csproj (in 43 ms).\\r\\n  Probe -\\u003E bin/Debug/net10.0/Probe.dll\\r\\nTest run for bin/Debug/net10.0/Probe.dll (.NETCoreApp,Version=v10.0)\\r\\nA total of 1 test files matched the specified pattern.\\r\\nResults File: \\u003Cexternal-path\\u003E\\r\\n\\r\\n\u0022,\r\n    \u0022stdErr\u0022: \u0022Could not find testhost for test source \\u0027bin/Debug/net10.0/Probe.dll\\u0027.\\r\\n\\r\\nVerify that:\\r\\n  - The test project references the \\u0027Microsoft.NET.Test.Sdk\\u0027 NuGet package.\\r\\n  - The project has been built and the output is in \\u0027bin/Debug/net10.0\\u0027.\\r\\n  - The project\\u0027s target framework matches the installed .NET runtime.\\r\\n\\r\\nTest Run Aborted.\\r\\n\u0022,\r\n    \u0022earlyKillReason\u0022: null\r\n  },\r\n  \u0022total\u0022: 0,\r\n  \u0022passed\u0022: 0,\r\n  \u0022failed\u0022: 0,\r\n  \u0022skipped\u0022: 0,\r\n  \u0022failures\u0022: [],\r\n  \u0022failuresOffset\u0022: 0,\r\n  \u0022failuresLimit\u0022: 25,\r\n  \u0022failuresTotal\u0022: 0,\r\n  \u0022hasMoreFailures\u0022: false,\r\n  \u0022failureEnvelope\u0022: {\r\n    \u0022errorKind\u0022: \u0022Unknown\u0022,\r\n    \u0022isRetryable\u0022: false,\r\n    \u0022summary\u0022: \u0022dotnet test exited with code 1 and produced TRX output despite the failed process. Inspect StdOutTail/StdErrTail for diagnosis.\u0022,\r\n    \u0022stdOutTail\u0022: \u0022  Determining projects to restore...\\r\\n  Restored Probe.csproj (in 43 ms).\\r\\n  Probe -\\u003E bin/Debug/net10.0/Probe.dll\\r\\nTest run for bin/Debug/net10.0/Probe.dll (.NETCoreApp,Version=v10.0)\\r\\nA total of 1 test files matched the specified pattern.\\r\\nResults File: \\u003Cexternal-path\\u003E\\r\\n\\r\\n\u0022,\r\n    \u0022stdErrTail\u0022: \u0022Could not find testhost for test source \\u0027bin/Debug/net10.0/Probe.dll\\u0027.\\r\\n\\r\\nVerify that:\\r\\n  - The test project references the \\u0027Microsoft.NET.Test.Sdk\\u0027 NuGet package.\\r\\n  - The project has been built and the output is in \\u0027bin/Debug/net10.0\\u0027.\\r\\n  - The project\\u0027s target framework matches the installed .NET runtime.\\r\\n\\r\\nTest Run Aborted.\\r\\n\u0022\r\n  },\r\n  \u0022commandDurationMs\u0022: 2279,\r\n  \u0022_meta\u0022: {\r\n    \u0022gateMode\u0022: \u0022rw-lock\u0022,\r\n    \u0022queuedMs\u0022: 4,\r\n    \u0022heldMs\u0022: 4,\r\n    \u0022elapsedMs\u0022: 2314\r\n  }\r\n}"}]},"id":3,"jsonrpc":"2.0"}
```

Event 3001 record:

```json
{"ts":"<ts>","level":"Information","category":"RoslynMcp.Roslyn.Services.GatedCommandExecutor","eventId":3001,"message":"Executed dotnet command (ExitCode=1)","correlationId":"<correlation-id>","eventName":"LogCommandExecuted","fields":{"exitCode":1}}
```

### `2026-07-28`, base

Request:

```json
{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"test_run","arguments":{"workspaceId":"<workspace-id>","filter":"FullyQualifiedName~SENTINEL-log-filter"},"_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientInfo":{"name":"capture","version":"1.0"},"io.modelcontextprotocol/clientCapabilities":{}}}}
```

Response:

```json
{"result":{"content":[{"type":"text","text":"{\r\n  \u0022execution\u0022: {\r\n    \u0022command\u0022: \u0022dotnet\u0022,\r\n    \u0022arguments\u0022: [\r\n      \u0022test\u0022,\r\n      \u0022Probe.csproj\u0022,\r\n      \u0022--nologo\u0022,\r\n      \u0022--logger\u0022,\r\n      \u0022trx\u0022,\r\n      \u0022--results-directory\u0022,\r\n      \u0022\\u003Cresults-directory\\u003E\u0022,\r\n      \u0022--filter\u0022,\r\n      \u0022\\u003Credacted\\u003E\u0022\r\n    ],\r\n    \u0022workingDirectory\u0022: \u0022.\u0022,\r\n    \u0022targetPath\u0022: \u0022Probe.csproj\u0022,\r\n    \u0022exitCode\u0022: 1,\r\n    \u0022succeeded\u0022: false,\r\n    \u0022durationMs\u0022: 2658,\r\n    \u0022stdOut\u0022: \u0022  Determining projects to restore...\\r\\n  Restored Probe.csproj (in 46 ms).\\r\\n  Probe -\\u003E bin/Debug/net10.0/Probe.dll\\r\\nTest run for bin/Debug/net10.0/Probe.dll (.NETCoreApp,Version=v10.0)\\r\\nA total of 1 test files matched the specified pattern.\\r\\nResults File: \\u003Cexternal-path\\u003E\\r\\n\\r\\n\u0022,\r\n    \u0022stdErr\u0022: \u0022Could not find testhost for test source \\u0027bin/Debug/net10.0/Probe.dll\\u0027.\\r\\n\\r\\nVerify that:\\r\\n  - The test project references the \\u0027Microsoft.NET.Test.Sdk\\u0027 NuGet package.\\r\\n  - The project has been built and the output is in \\u0027bin/Debug/net10.0\\u0027.\\r\\n  - The project\\u0027s target framework matches the installed .NET runtime.\\r\\n\\r\\nTest Run Aborted.\\r\\n\u0022,\r\n    \u0022earlyKillReason\u0022: null\r\n  },\r\n  \u0022total\u0022: 0,\r\n  \u0022passed\u0022: 0,\r\n  \u0022failed\u0022: 0,\r\n  \u0022skipped\u0022: 0,\r\n  \u0022failures\u0022: [],\r\n  \u0022failuresOffset\u0022: 0,\r\n  \u0022failuresLimit\u0022: 25,\r\n  \u0022failuresTotal\u0022: 0,\r\n  \u0022hasMoreFailures\u0022: false,\r\n  \u0022failureEnvelope\u0022: {\r\n    \u0022errorKind\u0022: \u0022Unknown\u0022,\r\n    \u0022isRetryable\u0022: false,\r\n    \u0022summary\u0022: \u0022dotnet test exited with code 1 and produced TRX output despite the failed process. Inspect StdOutTail/StdErrTail for diagnosis.\u0022,\r\n    \u0022stdOutTail\u0022: \u0022  Determining projects to restore...\\r\\n  Restored Probe.csproj (in 46 ms).\\r\\n  Probe -\\u003E bin/Debug/net10.0/Probe.dll\\r\\nTest run for bin/Debug/net10.0/Probe.dll (.NETCoreApp,Version=v10.0)\\r\\nA total of 1 test files matched the specified pattern.\\r\\nResults File: \\u003Cexternal-path\\u003E\\r\\n\\r\\n\u0022,\r\n    \u0022stdErrTail\u0022: \u0022Could not find testhost for test source \\u0027bin/Debug/net10.0/Probe.dll\\u0027.\\r\\n\\r\\nVerify that:\\r\\n  - The test project references the \\u0027Microsoft.NET.Test.Sdk\\u0027 NuGet package.\\r\\n  - The project has been built and the output is in \\u0027bin/Debug/net10.0\\u0027.\\r\\n  - The project\\u0027s target framework matches the installed .NET runtime.\\r\\n\\r\\nTest Run Aborted.\\r\\n\u0022\r\n  },\r\n  \u0022commandDurationMs\u0022: 2684,\r\n  \u0022_meta\u0022: {\r\n    \u0022gateMode\u0022: \u0022rw-lock\u0022,\r\n    \u0022queuedMs\u0022: 3,\r\n    \u0022heldMs\u0022: 4,\r\n    \u0022elapsedMs\u0022: 2716\r\n  }\r\n}"}],"resultType":"complete","_meta":{"io.modelcontextprotocol/serverInfo":{"name":"roslyn-mcp","title":"Roslyn MCP Server","version":"5.6.0.0"}}},"id":2,"jsonrpc":"2.0"}
```

Event 3001 record:

```json
{"ts":"<ts>","level":"Information","category":"RoslynMcp.Roslyn.Services.GatedCommandExecutor","eventId":3001,"message":"Executed dotnet command for <fixture>\\Probe.csproj: test <fixture>\\Probe.csproj --nologo --logger trx --results-directory <temp>\\RoslynMcpTestResults\\<run-id> --filter FullyQualifiedName~SENTINEL-log-filter (ExitCode=1)","correlationId":"<correlation-id>","eventName":"LogCommandExecuted","fields":{"targetPath":"<fixture>\\Probe.csproj","arguments":"test <fixture>\\Probe.csproj --nologo --logger trx --results-directory <temp>\\RoslynMcpTestResults\\<run-id> --filter FullyQualifiedName~SENTINEL-log-filter","exitCode":1}}
```

### `2026-07-28`, change

Request:

```json
{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"test_run","arguments":{"workspaceId":"<workspace-id>","filter":"FullyQualifiedName~SENTINEL-log-filter"},"_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientInfo":{"name":"capture","version":"1.0"},"io.modelcontextprotocol/clientCapabilities":{}}}}
```

Response:

```json
{"result":{"content":[{"type":"text","text":"{\r\n  \u0022execution\u0022: {\r\n    \u0022command\u0022: \u0022dotnet\u0022,\r\n    \u0022arguments\u0022: [\r\n      \u0022test\u0022,\r\n      \u0022Probe.csproj\u0022,\r\n      \u0022--nologo\u0022,\r\n      \u0022--logger\u0022,\r\n      \u0022trx\u0022,\r\n      \u0022--results-directory\u0022,\r\n      \u0022\\u003Cresults-directory\\u003E\u0022,\r\n      \u0022--filter\u0022,\r\n      \u0022\\u003Credacted\\u003E\u0022\r\n    ],\r\n    \u0022workingDirectory\u0022: \u0022.\u0022,\r\n    \u0022targetPath\u0022: \u0022Probe.csproj\u0022,\r\n    \u0022exitCode\u0022: 1,\r\n    \u0022succeeded\u0022: false,\r\n    \u0022durationMs\u0022: 2402,\r\n    \u0022stdOut\u0022: \u0022  Determining projects to restore...\\r\\n  Restored Probe.csproj (in 52 ms).\\r\\n  Probe -\\u003E bin/Debug/net10.0/Probe.dll\\r\\nTest run for bin/Debug/net10.0/Probe.dll (.NETCoreApp,Version=v10.0)\\r\\nA total of 1 test files matched the specified pattern.\\r\\nResults File: \\u003Cexternal-path\\u003E\\r\\n\\r\\n\u0022,\r\n    \u0022stdErr\u0022: \u0022Could not find testhost for test source \\u0027bin/Debug/net10.0/Probe.dll\\u0027.\\r\\n\\r\\nVerify that:\\r\\n  - The test project references the \\u0027Microsoft.NET.Test.Sdk\\u0027 NuGet package.\\r\\n  - The project has been built and the output is in \\u0027bin/Debug/net10.0\\u0027.\\r\\n  - The project\\u0027s target framework matches the installed .NET runtime.\\r\\n\\r\\nTest Run Aborted.\\r\\n\u0022,\r\n    \u0022earlyKillReason\u0022: null\r\n  },\r\n  \u0022total\u0022: 0,\r\n  \u0022passed\u0022: 0,\r\n  \u0022failed\u0022: 0,\r\n  \u0022skipped\u0022: 0,\r\n  \u0022failures\u0022: [],\r\n  \u0022failuresOffset\u0022: 0,\r\n  \u0022failuresLimit\u0022: 25,\r\n  \u0022failuresTotal\u0022: 0,\r\n  \u0022hasMoreFailures\u0022: false,\r\n  \u0022failureEnvelope\u0022: {\r\n    \u0022errorKind\u0022: \u0022Unknown\u0022,\r\n    \u0022isRetryable\u0022: false,\r\n    \u0022summary\u0022: \u0022dotnet test exited with code 1 and produced TRX output despite the failed process. Inspect StdOutTail/StdErrTail for diagnosis.\u0022,\r\n    \u0022stdOutTail\u0022: \u0022  Determining projects to restore...\\r\\n  Restored Probe.csproj (in 52 ms).\\r\\n  Probe -\\u003E bin/Debug/net10.0/Probe.dll\\r\\nTest run for bin/Debug/net10.0/Probe.dll (.NETCoreApp,Version=v10.0)\\r\\nA total of 1 test files matched the specified pattern.\\r\\nResults File: \\u003Cexternal-path\\u003E\\r\\n\\r\\n\u0022,\r\n    \u0022stdErrTail\u0022: \u0022Could not find testhost for test source \\u0027bin/Debug/net10.0/Probe.dll\\u0027.\\r\\n\\r\\nVerify that:\\r\\n  - The test project references the \\u0027Microsoft.NET.Test.Sdk\\u0027 NuGet package.\\r\\n  - The project has been built and the output is in \\u0027bin/Debug/net10.0\\u0027.\\r\\n  - The project\\u0027s target framework matches the installed .NET runtime.\\r\\n\\r\\nTest Run Aborted.\\r\\n\u0022\r\n  },\r\n  \u0022commandDurationMs\u0022: 2431,\r\n  \u0022_meta\u0022: {\r\n    \u0022gateMode\u0022: \u0022rw-lock\u0022,\r\n    \u0022queuedMs\u0022: 3,\r\n    \u0022heldMs\u0022: 3,\r\n    \u0022elapsedMs\u0022: 2460\r\n  }\r\n}"}],"resultType":"complete","_meta":{"io.modelcontextprotocol/serverInfo":{"name":"roslyn-mcp","title":"Roslyn MCP Server","version":"5.6.0.0"}}},"id":2,"jsonrpc":"2.0"}
```

Event 3001 record:

```json
{"ts":"<ts>","level":"Information","category":"RoslynMcp.Roslyn.Services.GatedCommandExecutor","eventId":3001,"message":"Executed dotnet command (ExitCode=1)","correlationId":"<correlation-id>","eventName":"LogCommandExecuted","fields":{"exitCode":1}}
```
