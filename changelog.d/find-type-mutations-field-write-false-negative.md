---
category: Fixed
---

- **Fixed:** `find_type_mutations` now binds writes to the analyzed instance: it reports private methods that directly write instance state (including `??=` coalescing assignments), event subscriptions, inherited framework collection mutators such as `this.Add(1)` in a `List<T>` subclass, and writes through nested array, inline-array and indexer paths, and it excludes writes to local or unrelated collections. Output membership changes: private members can now appear; writes to static collections (for example `StaticItems.Add(1)` on a `static readonly` field) are no longer reported; writes reached only through a parameter or local of another type (for example `input[0] = 1` on an `int[]` parameter, or `peer._counter = 1` on an unrelated type) are no longer reported, while writes through a parameter of the analyzed type still are. Closes `find-type-mutations-field-write-false-negative`.
