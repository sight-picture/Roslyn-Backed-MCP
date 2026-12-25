using Microsoft.CodeAnalysis;

namespace RoslynMcp.Roslyn.Helpers;

/// <summary>
/// Decides whether a type already implements the contract an interface extraction would generate. Only an interface of the
/// requested name, constructed with exactly the type parameters the generated one declares, can be that contract
/// (beside a non-generic <c>IFoo</c>, <c>IFoo&lt;T&gt;</c> is a different type).
/// </summary>
internal static class ImplementedInterfaceContract
{
    /// <summary>
    /// The interfaces that <paramref name="type"/> implements, directly or inherited, with the generated one's name,
    /// <paramref name="name"/>, and type arguments.
    /// </summary>
    public static IReadOnlyList<INamedTypeSymbol> FindNamed(INamedTypeSymbol type, string name, InterfaceTypeParameters typeParameters) =>
        type.AllInterfaces
            .Where(candidate => string.Equals(candidate.Name, name, StringComparison.Ordinal) &&
                candidate.TypeArguments.AsEnumerable().SequenceEqual(typeParameters.Symbols, SymbolEqualityComparer.Default))
            .ToList();

    /// <summary>
    /// The first of <paramref name="named"/> whose members (its own and its base interfaces') are implemented by every member in
    /// <paramref name="requested"/>, or null. A member that implements the interface only explicitly does not count, and an empty
    /// request is never covered (the extraction's own "no members" refusal must still fire).
    /// </summary>
    public static INamedTypeSymbol? FindCovering(
        INamedTypeSymbol type, IReadOnlyList<INamedTypeSymbol> named, IReadOnlyCollection<ISymbol> requested)
    {
        if (requested.Count == 0) return null;
        return named.FirstOrDefault(candidate => Covers(type, candidate, requested));
    }

    private static bool Covers(INamedTypeSymbol type, INamedTypeSymbol contract, IReadOnlyCollection<ISymbol> requested)
    {
        var implemented = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        foreach (var member in contract.AllInterfaces.Prepend(contract).SelectMany(candidate => candidate.GetMembers()))
        {
            if (type.FindImplementationForInterfaceMember(member) is { } implementation)
                implemented.Add(implementation.OriginalDefinition);
        }

        return requested.All(member => implemented.Contains(member.OriginalDefinition));
    }
}
