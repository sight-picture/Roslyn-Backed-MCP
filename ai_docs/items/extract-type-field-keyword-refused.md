# extract-type-field-keyword-refused — extract_type refuses a moved property that uses the field keyword

**row:** `extract-type-field-keyword-refused` · **pri:** `Medium` · **size:** `M` · **verified:** `cf3b97988fed29118cb71821b34d31d196b73f2d`

## Anchors

- `src/RoslynMcp.Roslyn/Services/TypeExtractionService.cs:1638` — `CollectExtractTypeBlockingDependencies`.
- `src/RoslynMcp.Roslyn/Services/TypeExtractionInstanceIdentity.cs:61` — `IsReceiverOfMovedMember` must accept the backing field too.

## Acceptance

- [ ] A moved property using `field` previews, and its backing field is not treated as a remaining dependency or an instance-identity use; a test red on current code covers it.

## Evidence

- P2, reach L2, origin pre-existing, I5.
- Trigger -> harm: `extract_type_preview` on `public int Probe { get => field; set => field = value; }` -> refused: "'int Src.Probe.field' which remains on the original type", although the field moves with the property.
- Seen in PR 2546's red run on `17ce03c2`.
- The instance-identity acceptance is from reading the code, not run.
