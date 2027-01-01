---
category: Fixed
---

- **Fixed:** `split_class_preview` and `split_service_with_di_preview` now give the new files the usings declared inside the source's namespaces, each in its own scope. Before, `split_class_preview` produced code that did not compile, and `split_service_with_di_preview` refused the split. Both now refuse nested namespaces that have their own usings under a namespace header that differs between build configurations; `split_class_preview` answers with an empty `previewToken` and `guidanceMessage`. The refusal also applies when the outer using is unused.
