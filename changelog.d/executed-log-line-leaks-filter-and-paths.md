---
category: Fixed
---

- **Fixed:** The `LogCommandExecuted` (3001) log record no longer contains the dotnet argument list (including caller test filters) or the target path. Migration: the `targetPath` and `arguments` fields are removed and the message text changed; use `CommandGateCompleted` with the same `correlationId` for the verb and target kind. Release-policy Rule 2, ADR 0056.
