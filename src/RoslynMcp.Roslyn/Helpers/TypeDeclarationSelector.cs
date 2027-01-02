using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using RoslynMcp.Core.Services;

namespace RoslynMcp.Roslyn.Helpers;

/// <summary>
/// Resolves a caller's type name against the declarations of one source file. A bare name matches at any
/// depth and arity; a dotted or <c>global::</c> name is the full name, and <c>`N</c> fixes a segment's
/// type-parameter count.
/// </summary>
internal static class TypeDeclarationSelector
{
    private const string GlobalPrefix = "global::";

    internal const string AmbiguousMessage =
        "The type name matches more than one declaration in the source document. Pass the name with its namespace " +
        "and containing types, add `N to a segment to choose its type-parameter count (`0 for none), or start it " +
        "with global:: for a global-namespace type.";

    /// <summary>The candidates <paramref name="typeName"/> names, in their given order.</summary>
    internal static IReadOnlyList<T> Matching<T>(IEnumerable<T> candidates, string typeName)
        where T : MemberDeclarationSyntax
    {
        var isGlobal = typeName.StartsWith(GlobalPrefix, StringComparison.Ordinal);
        var segments = (isGlobal ? typeName[GlobalPrefix.Length..] : typeName).Split('.');
        var isFullName = isGlobal || segments.Length > 1;
        return candidates.Where(candidate => Matches(candidate, segments, isFullName)).ToArray();
    }

    /// <summary>
    /// The first declaration when every match is a part of one type, or <see langword="null"/> when nothing
    /// matched. Matches of several types are refused: declaration order must not choose between them.
    /// </summary>
    internal static T? SingleType<T>(IReadOnlyList<T> matches)
        where T : MemberDeclarationSyntax
    {
        if (matches.Count == 0)
            return null;

        return NamesSeveralTypes(matches)
            ? throw new PublicInvalidOperationException(AmbiguousMessage)
            : matches[0];
    }

    /// <summary>Whether the matches are more than parts of one type.</summary>
    internal static bool NamesSeveralTypes<T>(IReadOnlyList<T> matches)
        where T : MemberDeclarationSyntax =>
        matches.Select(match => GetQualifiedTypeNames(match).Identity).Distinct(StringComparer.Ordinal).Skip(1).Any();

    /// <summary>
    /// The namespace-and-containing-type qualified name of a type-like declaration: <c>Identity</c> carries
    /// each type's arity (<c>Ns.Outer`1.Foo</c>), <c>Display</c> does not.
    /// </summary>
    internal static (string Identity, string Display) GetQualifiedTypeNames(MemberDeclarationSyntax declaration)
    {
        var namespaceSegments = NamespaceSegments(declaration);
        var types = TypeChain(declaration);
        var display = string.Join('.', namespaceSegments.Concat(types.Select(Name)));
        var identity = string.Join('.', namespaceSegments.Concat(types.Select(type =>
            Arity(type) is var arity and > 0 ? $"{Name(type)}`{arity}" : Name(type))));
        return (identity, display);
    }

    private static bool Matches(MemberDeclarationSyntax declaration, string[] segments, bool isFullName)
    {
        if (!isFullName)
            return MatchesType(declaration, segments[0]);

        var namespaceSegments = NamespaceSegments(declaration);
        var types = TypeChain(declaration);
        return segments.Length == namespaceSegments.Length + types.Length
            && namespaceSegments.Zip(segments).All(pair =>
                string.Equals(pair.First, Unescaped(pair.Second), StringComparison.Ordinal))
            && types.Zip(segments.Skip(namespaceSegments.Length)).All(pair => MatchesType(pair.First, pair.Second));
    }

    private static bool MatchesType(MemberDeclarationSyntax declaration, string segment)
    {
        var tick = segment.IndexOf('`');
        if (tick >= 0)
        {
            if (!int.TryParse(segment.AsSpan(tick + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var arity)
                || arity != Arity(declaration))
            {
                return false;
            }

            segment = segment[..tick];
        }

        return segment.Length > 0 && string.Equals(Name(declaration), Unescaped(segment), StringComparison.Ordinal);
    }

    private static string[] NamespaceSegments(MemberDeclarationSyntax declaration) => declaration.Ancestors()
        .OfType<BaseNamespaceDeclarationSyntax>()
        .Reverse()
        .SelectMany(static scope => NamespaceNameIdentity.Of(scope.Name).Split('.'))
        .ToArray();

    /// <summary>The containing types, outermost first, then the declaration itself.</summary>
    private static MemberDeclarationSyntax[] TypeChain(MemberDeclarationSyntax declaration) =>
        [.. declaration.Ancestors().OfType<TypeDeclarationSyntax>().Reverse(), declaration];

    private static string Name(MemberDeclarationSyntax declaration) =>
        NamespaceMemberClassifier.GetTypeLikeIdentifier(declaration).ValueText;

    private static int Arity(MemberDeclarationSyntax declaration) => declaration switch
    {
        TypeDeclarationSyntax type => type.TypeParameterList?.Parameters.Count ?? 0,
        DelegateDeclarationSyntax @delegate => @delegate.TypeParameterList?.Parameters.Count ?? 0,
        _ => 0,
    };

    private static string Unescaped(string segment) => segment.StartsWith('@') ? segment[1..] : segment;
}
