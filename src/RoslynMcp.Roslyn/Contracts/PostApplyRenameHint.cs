namespace RoslynMcp.Roslyn.Contracts;

/// <summary>
/// Hint for rotating a handle after a rename apply: the declaration position (stable across renames)
/// and the expected new name, so the apply path can re-resolve the renamed symbol and verify it landed
/// where expected. Stored inside the rename's preview entry, so it lives exactly as long as the token.
/// </summary>
public sealed record PostApplyRenameHint(
    string DeclarationFilePath,
    int DeclarationLine,
    int DeclarationColumn,
    string ExpectedNewName);
