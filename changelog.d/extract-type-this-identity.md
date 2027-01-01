---
category: Fixed
---

- **Fixed:** `extract_type_preview` now refuses an extraction when a moved member depends on the object it runs on: `this` or `base` used as a value (`lock (this)`, passing `this` as an argument, `base.ToString()`), an inherited or `System.Object` member used on that object (`GetType()`, a base-class `ToString()` override), or `[MethodImpl(MethodImplOptions.Synchronized)]` on a moved method or accessor. These previously previewed successfully and changed behavior when applied, because the object became the extracted type. The refusal is an empty `previewToken` with a `guidanceMessage` naming the members. Reaching members that move together directly through `this` (`this.Helper()`) still previews; an alias of `this` or `this?.Helper()` is refused too.
