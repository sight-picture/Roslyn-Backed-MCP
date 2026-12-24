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
    /// Builds an empty namespace from a conditional source header. It is parsed under the receiving
    /// symbols and the source file's <paramref name="definitions"/>, so the same branch stays active.
    /// <c>BeforeMembers</c> is the trivia that must precede whatever is put inside: the other
    /// branches of a header that carries its own delimiter.
    /// </summary>
    internal static (BaseNamespaceDeclarationSyntax Declaration, SyntaxTriviaList BeforeMembers) CreateConditional(
        NamespaceHeader header, string definitions, CSharpParseOptions receivingOptions)
    {
        var text = header.Text
            ?? throw InvalidOperationErrors.Internal("A conditional namespace needs its source header.");
        var newLine = Environment.NewLine;
        var separator = text.EndsWith('\n') ? string.Empty : newLine;
        string opening;
        bool block;
        if (header.HasDelimiter)
        {
            block = header.OpensBlock;
            opening = text + separator;
        }
        else
        {
            block = receivingOptions.LanguageVersion < LanguageVersion.CSharp10;
            opening = text + (block ? separator + "{" + newLine : ";" + newLine);
        }

        const string sentinel = "class __Sentinel { }";
        var unit = SyntaxFactory.ParseCompilationUnit(
            definitions + opening + sentinel + newLine + (block ? "}" + newLine : string.Empty),
            options: receivingOptions);
        if (unit.ContainsDiagnostics && unit.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error) ||
            unit.Members is not [BaseNamespaceDeclarationSyntax { Members: [ClassDeclarationSyntax marker] } declaration])
        {
            throw InvalidOperationErrors.Internal("The conditional namespace header did not parse as one namespace.");
        }

        var leading = SyntaxFactory.TriviaList(declaration.GetLeadingTrivia()
            .Where(trivia => trivia.FullSpan.Start >= definitions.Length));
        var beforeMembers = marker.GetLeadingTrivia();
        return (declaration.WithMembers(default).WithLeadingTrivia(leading), beforeMembers);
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
