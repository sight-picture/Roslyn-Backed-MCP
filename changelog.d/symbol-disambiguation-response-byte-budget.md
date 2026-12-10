---
category: Changed
---

- **Changed:** An ambiguous `metadataName` reply from `go_to_definition` or `find_references` that would exceed a 32,000-byte budget (`ROSLYNMCP_DISAMBIGUATION_RESPONSE_MAX_BYTES`) is now split into pages: `candidates` holds one page, `hasMore` and `nextCandidateOffset` continue it through the new `candidateOffset` parameter, and `count` stays the total number of candidates. Closes `symbol-disambiguation-response-byte-budget`.
