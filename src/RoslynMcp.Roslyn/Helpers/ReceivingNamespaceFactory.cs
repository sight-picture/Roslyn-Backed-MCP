using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using RoslynMcp.Core.Services;

namespace RoslynMcp.Roslyn.Helpers;

internal static class ReceivingNamespaceFactory
{
    internal static CSharpParseOptions RequireCSharpOptions(ParseOptions? receivingOptions) =>
        receivingOptions as CSharpParseOptions
        ?? throw InvalidOperationErrors.Internal("The receiving project must have C# parse options.");

    internal static BaseNamespaceDeclarationSyntax? Create(string namespaceName, CSharpParseOptions receivingOptions)
    {
        ArgumentNullException.ThrowIfNull(receivingOptions);
        if (string.IsNullOrWhiteSpace(namespaceName))
            return null;

        var name = CreateName(namespaceName);
        return receivingOptions.LanguageVersion < LanguageVersion.CSharp10
            ? SyntaxFactory.NamespaceDeclaration(name)
            : SyntaxFactory.FileScopedNamespaceDeclaration(name);
    }

    /// <summary>
    /// Validates caller-supplied dotted namespace text, which <see cref="CreateName"/> would silently
    /// truncate or splice into the file. Returns the canonical spelling (segments trimmed, escapes
    /// decoded, keywords escaped), or null when a segment is not exactly one C# identifier.
    /// </summary>
    internal static string? TryNormalizeName(string namespaceName)
    {
        var segments = namespaceName.Split('.');
        for (var index = 0; index < segments.Length; index++)
        {
            var text = EscapeKeywordSegment(segments[index].Trim());
            var token = SyntaxFactory.ParseToken(text);
            if (!token.IsKind(SyntaxKind.IdentifierToken) || token.ContainsDiagnostics || token.Text.Length != text.Length)
                return null;
            segments[index] = EscapeKeywordSegment(token.ValueText);
        }

        return string.Join('.', segments);
    }

    /// <summary>
    /// Parses a dotted namespace name, escaping each keyword segment with <c>@</c>. The single
    /// definition every namespace-declaration builder shares, so a keyword segment never parses
    /// into a missing identifier.
    /// </summary>
    internal static NameSyntax CreateName(string namespaceName) =>
        SyntaxFactory.ParseName(string.Join('.', namespaceName.Split('.').Select(EscapeKeywordSegment)));

    private static string EscapeKeywordSegment(string segment)
    {
        return segment.StartsWith('@') || SyntaxFacts.GetKeywordKind(segment) == SyntaxKind.None
            ? segment
            : '@' + segment;
    }
}
