---
category: Fixed
---

- **Fixed:** `extract_and_wire_interface_preview` now binds `IServiceCollection` DI registrations semantically instead of running raw `String.Replace` calls, supporting qualified, `global::`, aliased, spaced, multiline, factory, keyed, `TryAdd`, explicit static, and `using static` registrations while preserving comments, string literals, `#if`-disabled blocks, instance overloads, and unrelated same-named methods or types. Closes `extract-and-wire-semantic-registration-rewrite`.
