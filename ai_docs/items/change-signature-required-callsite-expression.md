# change-signature-required-callsite-expression — Separate the caller argument from declaration optionality

**row:** `change-signature-required-callsite-expression` · **pri:** `Medium` · **size:** `M`

## Anchors

- `src/RoslynMcp.Host.Stdio/Tools/ChangeSignatureTools.cs:41`
- `src/RoslynMcp.Roslyn/Services/ChangeSignatureService.cs:163`
- `tests/RoslynMcp.Tests/ChangeSignaturePreviewTests.cs`

## Acceptance

- [ ] Preview an added required parameter before existing required parameters with a caller expression such as `Directory.CreateDirectory`. The preview leaves the declaration required, updates every existing caller, and compiles.
- [ ] Keep established optional-parameter behavior for existing callers of `change_signature_preview` (currently `experimental`). Make the declaration and caller-expression contracts explicit.

## Evidence

- L1, pre-existing, P1, I5. An add preview with `parameterType: Func<string, DirectoryInfo>`, `position: 2`, and `defaultValue: Directory.CreateDirectory` in a method with required parameters still following rejected a valid required-parameter change. Roslyn MCP `5.5.0+248eac4ed6c5fc2eadda35db8b7f5e4617d15f2b`.
- Error: `The requested signature change introduces compiler diagnostic CS1737. Retain declaration grammar, parameter dependencies, and valid constructor initialization.`
- Source at `7c53d800a25cba9d96f1ccd60a45b82c204249bc`: the tool describes `defaultValue` as a callsite value, but the service uses it for both declaration initializer and caller argument. With a value supplied, it inserts an optional declaration before required parameters. The C# compiler rejects that shape.

## Notes

Operator question (2027-01-02): approve an optional callsiteExpression input on the experimental change_signature_preview. Reviewer: D8 one-way door, no smaller design.
