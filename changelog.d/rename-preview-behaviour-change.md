---
category: Fixed
---

- **Fixed:** `rename_preview` now refuses a rename that would change what existing code does (a new name that takes over an inherited or merged-namespace name, makes a method implement an interface member, adds or removes a record's synthesized property, leaves a `CallerArgumentExpression` naming a parameter that no longer exists, or no longer compiles): it returns an empty `previewToken` and the reason in `guidanceMessage` where it previously returned a token. `change_signature_preview` `op=rename` and `symbol_refactor_preview` refuse the same renames with an error (a positional record that declares its own member for the renamed parameter is disclosed in `warnings` instead), and all three add a `warnings` entry for a project whose bindings could not be checked because it does not compile. Previews now compile the affected projects, so they take longer on large solutions.
