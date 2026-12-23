# linked-document-refusal-full-path — Remove absolute paths from linked-document refusals

**row:** `linked-document-refusal-full-path` · **pri:** `Low` · **size:** `S` · **verified:** `8c967ddba4d461bb3e481433583adbbf001373d8`

## Anchors

- `src/RoslynMcp.Roslyn/Services/InterfaceLinkedDocumentReconciler.cs:74`
- `src/RoslynMcp.Roslyn/Services/InterfaceLinkedDocumentReconciler.cs:94`

## Acceptance

- [ ] Both `PublicInvalidOperationException` messages name the file without its absolute server path; a test reads the decoded message.

## Evidence

- Impact: absolute path on the wire to the local client. Reach L2, P2, origin pre-existing (I5). Found by the #2404 review.
