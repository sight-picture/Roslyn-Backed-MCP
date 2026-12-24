# split-duplicate-conditional-namespace-over-refused — Check split previews of a namespace repeated in both #if branches

**row:** `split-duplicate-conditional-namespace-over-refused` · **pri:** `Medium` · **size:** `S` · **verified:** `359630c701147b4ec360cea3976f2a4dc782424a`

## Anchors

- `src/RoslynMcp.Roslyn/Helpers/NamespaceMemberClassifier.cs:70` — `ReadContainingNamespaceHeader`.

## Acceptance

- [ ] First reproduce: a type declared inside balanced same-name namespace blocks in both `#if` branches, through both split previews.
- [ ] If refused, preview and compile in both configurations, or record why the refusal is required and close.

## Evidence

- Trigger: each branch holds a complete block of the same namespace. Harm: a possible refusal of a valid split. P2, L2, origin unknown, I-row I5. Unverified.
