# extract-method-ref-struct-alias-copied-by-value — Keep writes through a ref-struct alias in extract_method

**row:** `extract-method-ref-struct-alias-copied-by-value` · **pri:** `High` · **size:** `S` · **verified:** `32ea454ac03cc0df40a93116b2305983a5122ad1`

## Anchors

- `src/RoslynMcp.Roslyn/Services/ExtractMethodService.cs:426` — by-reference passing is decided by `CopyCanDiverge`.
- `src/RoslynMcp.Roslyn/Helpers/ExtractMethodSafety.cs:141` — only closures and writes made through the variable itself in the selection count.
- `src/RoslynMcp.Roslyn/Helpers/ExtractMethodSafety.cs:375` — the reference refusal covers `ref` locals and `in` parameters, not a ref struct holding a ref.

## Acceptance

- [ ] `var s = new Span<int>(ref n); /*selection*/ s[0] = 5; Console.WriteLine(n);` prints 5 after apply, or the preview refuses.
- [ ] A selection with an unaliased local still passes it by value.

## Evidence

- Trigger: a ref struct created from `ref n` outside the selection is written through inside it, then `n` is read. Harm: the extracted method reads the old value and it compiles. Stable tool. P0, L2, origin pre-existing, I-row I3. By reading, not reproduced.
