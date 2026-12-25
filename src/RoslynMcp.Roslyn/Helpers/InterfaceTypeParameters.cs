using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using RoslynMcp.Core.Services;

namespace RoslynMcp.Roslyn.Helpers;

/// <summary>
/// The type parameters of a source type and its containing types that the generated interface declares, outermost first. A
/// slot is a nesting depth and an ordinal, so the same record maps any construction of the source type, in any compilation,
/// to the interface's type arguments. With no slot the interface is non-generic.
/// </summary>
internal sealed class InterfaceTypeParameters
{
    private static readonly SymbolDisplayFormat _argumentFormat = SymbolDisplayFormat.MinimallyQualifiedFormat
        .AddMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    private readonly (int Depth, int Ordinal)[] _slots;
    private readonly int _sourceDepth;

    private InterfaceTypeParameters(INamedTypeSymbol source, IEnumerable<ITypeParameterSymbol> declared)
    {
        var chain = Chain(source.OriginalDefinition);
        _sourceDepth = chain.Count - 1;
        _slots = declared.Select(parameter => (Depth: DepthOf(chain, parameter), parameter.Ordinal))
            .OrderBy(slot => slot.Depth).ThenBy(slot => slot.Ordinal).ToArray();
        Symbols = _slots.Select(slot => chain[slot.Depth].TypeParameters[slot.Ordinal]).ToArray();
    }

    /// <summary>The source type parameters the interface declares, in declaration order.</summary>
    internal IReadOnlyList<ITypeParameterSymbol> Symbols { get; }

    internal int Arity => _slots.Length;

    /// <summary><paramref name="declared"/> must be type parameters of <paramref name="source"/> or of its containing types.</summary>
    internal static InterfaceTypeParameters From(INamedTypeSymbol source, IEnumerable<ITypeParameterSymbol> declared) =>
        new(source, declared);

    /// <summary>The slots <paramref name="generated"/>, extracted from <paramref name="source"/>, declares, matched by name.</summary>
    internal static InterfaceTypeParameters Of(INamedTypeSymbol source, INamedTypeSymbol generated)
    {
        var innermostFirst = Chain(source.OriginalDefinition).AsEnumerable().Reverse()
            .SelectMany(type => type.TypeParameters).ToArray();
        return new(source, generated.TypeParameters.Select(declared =>
            innermostFirst.FirstOrDefault(parameter => parameter.Name == declared.Name)
                ?? throw InvalidOperationErrors.Internal("Generated interface type parameter has no source role.")));
    }

    internal string MetadataName(string name) => Arity == 0 ? name : name + "`" + Arity;

    /// <summary>The interface's type arguments for <paramref name="constructed"/>, a construction of the source type.</summary>
    internal ImmutableArray<ITypeSymbol> ArgumentsFor(INamedTypeSymbol constructed)
    {
        var chain = Chain(constructed);
        return _slots.Select(slot => chain[slot.Depth].TypeArguments[slot.Ordinal]).ToImmutableArray();
    }

    /// <summary>A reference to <paramref name="generated"/> that stands for <paramref name="constructed"/> at <paramref name="position"/>.</summary>
    internal TypeSyntax SpellReference(INamedTypeSymbol generated, INamedTypeSymbol constructed, SemanticModel model, int position) =>
        Arity == 0
            ? GeneratedInterfaceReference.Spell(generated, model, position)
            : GeneratedInterfaceReference.SpellConstructed(generated, ArgumentsFor(constructed).Select(argument =>
                (SyntaxFactory.ParseTypeName(argument.ToMinimalDisplayString(model, position, _argumentFormat)), argument)).ToArray(),
                model, position);

    /// <summary>
    /// The replacement for <paramref name="written"/>, a spelling of the source type. The written type arguments are kept when
    /// they are exactly the interface's (<paramref name="rewritten"/> carries any replacement made inside them); otherwise the
    /// arguments are spelled from the bound type.
    /// </summary>
    internal TypeSyntax SpellUsage(INamedTypeSymbol generated, SemanticModel model, TypeSyntax written, TypeSyntax rewritten)
    {
        if (Arity == 0) return GeneratedInterfaceReference.Spell(generated, model, written.SpanStart);

        var constructed = model.GetTypeInfo(written).Type as INamedTypeSymbol
            ?? model.GetSymbolInfo(written).Symbol as INamedTypeSymbol
            ?? throw InvalidOperationErrors.Internal("A usage of the extracted type has no bound type.");
        if (Arity != constructed.Arity || _slots.Where((slot, i) => slot != (_sourceDepth, i)).Any() ||
            Leaf(written) is not GenericNameSyntax writtenName || Leaf(rewritten) is not GenericNameSyntax rewrittenName)
        {
            return SpellReference(generated, constructed, model, written.SpanStart);
        }

        var spelling = GeneratedInterfaceReference.SpellConstructed(generated,
            writtenName.TypeArgumentList.Arguments.Zip(ArgumentsFor(constructed)).ToArray(), model, written.SpanStart);
        var leaf = (GenericNameSyntax)Leaf(spelling);
        return spelling.ReplaceNode(leaf, leaf.WithTypeArgumentList(rewrittenName.TypeArgumentList));
    }

    private static SimpleNameSyntax Leaf(TypeSyntax spelling) => spelling switch
    {
        QualifiedNameSyntax qualified => qualified.Right,
        AliasQualifiedNameSyntax aliased => aliased.Name,
        SimpleNameSyntax simple => simple,
        _ => SyntaxFactory.IdentifierName(string.Empty),
    };

    private static int DepthOf(IReadOnlyList<INamedTypeSymbol> chain, ITypeParameterSymbol parameter)
    {
        for (var depth = 0; depth < chain.Count; depth++)
        {
            if (SymbolEqualityComparer.Default.Equals(chain[depth], parameter.DeclaringType)) return depth;
        }

        throw InvalidOperationErrors.Internal("Interface type parameter is not declared by the source type chain.");
    }

    /// <summary><paramref name="type"/> and its containing types, outermost first.</summary>
    internal static IReadOnlyList<INamedTypeSymbol> Chain(INamedTypeSymbol type)
    {
        var chain = new List<INamedTypeSymbol>();
        for (var current = type; current is not null; current = current.ContainingType) chain.Add(current);
        chain.Reverse();
        return chain;
    }
}
