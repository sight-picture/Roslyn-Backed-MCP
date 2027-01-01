---
category: Fixed
---

- **Fixed:** `extract_type_preview` now refuses an extraction when a reflection lookup (`Type`/`TypeInfo`/`IReflect` `Get*`, `FindMembers` and `Declared*`, `GetRuntime*`, `Delegate.CreateDelegate`, string-named `Expression` factories), a `dynamic` member access or an `[UnsafeAccessor]` may name a member that would move, or, from moved code, a member that stays behind. These previously succeeded and failed at run time. The error category stays `InvalidOperation`, `exceptionType` is `ExtractionPreservationUnverifiedException`, and `blockingDependencies` lists each site. A lookup on a provably unrelated type or name still previews.
