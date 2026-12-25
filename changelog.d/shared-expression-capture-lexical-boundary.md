---
category: Fixed
---

- **Fixed:** `extract_shared_expression_to_helper_preview` now passes the helper only what the selection reads from outside itself: lambda parameters and pattern or `out var` variables declared inside it are no longer arguments, query range variables are, and a variable named only by `nameof` becomes a constant. It refuses a selection declaring a variable that outside code uses. That tool and `extract_method_preview` now keep the verbatim spelling of variables named by keywords, such as `@event`, and of `@select`, `@where` and other query keywords where the call lands inside a query expression, instead of emitting text that does not compile. Closes `shared-expression-capture-lexical-boundary`.
