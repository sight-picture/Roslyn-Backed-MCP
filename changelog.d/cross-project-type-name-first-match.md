---
category: Changed
---

- **Changed:** (experimental) `extract_interface_preview`, `extract_interface_cross_project_preview`, `dependency_inversion_preview`, `extract_and_wire_interface_preview`, `split_class_preview` and `split_service_with_di_preview` no longer pick the first declaration when a type name matches several types in the file (nested namesakes, `Foo` and `Foo<T>`, same name in two namespaces); they refuse with `InvalidOperation`. `move_type_to_project_preview` now prefers a top-level declaration over nested namesakes, refuses only when several top-level types match, and still gives the nested-type refusal when every match is nested. Pass a qualified name (`Ns.Outer.Foo`, ``Foo`1``, `global::Foo`) to choose. Partial parts of one type are not ambiguous. Default interface names now come from the selected declaration.
